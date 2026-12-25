using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using PureGate.Socket.Handling;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Storage, account and listener settings for an embedded server.</summary>
public sealed class ZoneTreeBlobServerOptions
{
  /// <summary>Directory reserved for the catalog, records, volumes and backups.</summary>
  public required string DataDirectory { get; init; }
  /// <summary>Accounts accepted by the server, keyed by case-sensitive name.</summary>
  public required IReadOnlyList<ZoneTreeBlobUser> Users { get; init; }
  // The daemon owns logins. Embedded callers supply the in-memory Users list.
  internal bool UseStoredUsers { get; init; }
  /// <summary>TCP and Unix socket listeners. A TCP port of zero selects an available port.</summary>
  public IReadOnlyList<EndPoint> EndPoints { get; init; } = [new IPEndPoint(IPAddress.Loopback, 7800)];
  /// <summary>Already listening sockets supplied by a service manager. Replaces EndPoints when nonempty. The server closes them on shutdown.</summary>
  public IReadOnlyList<Socket> ListenSockets { get; init; } = [];
  /// <summary>Certificate with a private key for all TCP listeners. Required outside loopback.</summary>
  public X509Certificate2 TlsCertificate { get; init; }
  /// <summary>Limit on concurrent connections per listener.</summary>
  public int MaxConnections { get; init; } = 1024;
  /// <summary>Limit on active writes in pieces and on temporary uploads for each connection.</summary>
  public int MaxUploadsPerConnection { get; init; } = 128;
  /// <summary>Volume and maintenance settings.</summary>
  public BlobStorageOptions Storage { get; init; } = new();
  /// <summary>Receives diagnostics from the server.</summary>
  public IZoneTreeLogger Logger { get; init; } = new ConsoleLogger();
}

/// <summary>Hosts a single writable data directory over TCP and Unix sockets.</summary>
public sealed class ZoneTreeBlobServer : IAsyncDisposable
{
  readonly BlobDatabase database;
  readonly List<SocketListener> listeners = [];
  readonly CancellationTokenSource stopping = new();
  readonly Task maintenance;
  readonly BlobHandler handler;
  readonly BlobUsers users;
  int disposed;

  ZoneTreeBlobServer(ZoneTreeBlobServerOptions options)
  {
    database = new BlobDatabase(options.DataDirectory, options.Storage, options.Logger, options.UseStoredUsers);
    try
    {
      var accounts = options.UseStoredUsers ? database.Metadata.ReadUsers() : options.Users;
      if (accounts.Count == 0)
        throw new InvalidDataException("No login records in the shared metadata tree.");
      users = new BlobUsers(accounts);
      handler = new BlobHandler(database, users, options.MaxUploadsPerConnection);
      maintenance = database.MaintainAsync(stopping.Token);
    }
    catch
    {
      database.Dispose();
      throw;
    }
  }

  /// <summary>Bound addresses, including the actual ports selected at startup.</summary>
  public IReadOnlyList<EndPoint> LocalEndPoints => listeners.Select(l => l.LocalEndPoint).ToArray();
  internal BlobDatabase Database => database;
  /// <summary>Number of active authenticated connections.</summary>
  public int ConnectionCount => handler.Connections.Count;

  /// <summary>Opens the storage directory exclusively, recovers pending changes and starts listening.</summary>
  public static async ValueTask<ZoneTreeBlobServer> StartAsync(ZoneTreeBlobServerOptions options, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);
    if ((options.EndPoints.Count == 0 && options.ListenSockets.Count == 0) || !options.UseStoredUsers && options.Users.Count == 0)
      throw new ArgumentException("At least one endpoint and user are required.", nameof(options));
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxConnections);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxUploadsPerConnection);
    if (options.TlsCertificate is { HasPrivateKey: false })
      throw new ArgumentException("The TLS certificate requires a private key.");
    var server = new ZoneTreeBlobServer(options);
    try
    {
      var auth = new ScramServerAuthenticator(server.users);
      var activated = options.ListenSockets.Count != 0;
      var count = activated ? options.ListenSockets.Count : options.EndPoints.Count;
      for (var index = 0; index < count; ++index)
      {
        var endpoint = activated ? options.ListenSockets[index].LocalEndPoint : options.EndPoints[index];
        var local = endpoint is UnixDomainSocketEndPoint;
        if (!local && options.TlsCertificate == null && (endpoint is not IPEndPoint ip || !IPAddress.IsLoopback(ip.Address)))
          throw new ArgumentException("TCP endpoints outside loopback require TLS.");
        var fabric = new SocketFabricOptions
        {
          NodeId = "ztblobd",
          Codec = WireCodec.Shared,
          OptimizeLocalRequests = true,
          MaxConnections = options.MaxConnections,
          Authenticator = auth,
          // A pending append can be waiting for a turn held by an upload on this connection.
          HandlerLanes = [new SocketHandlerLane(WireBlobs.Service, WireBlobs.AppendPiece, 16),
              new SocketHandlerLane(WireBlobs.Service, WireBlobs.CommitAppend, 16),
              new SocketHandlerLane(WireBlobs.Service, WireBlobs.AbortPieces, 16)],
          StreamFilter = local || options.TlsCertificate == null ? NoSocketStreamFilter.Shared :
              new TlsSocketStreamFilter(_ => throw new NotSupportedException(),
                  _ => new SslServerAuthenticationOptions { ServerCertificate = options.TlsCertificate })
        };
        var listener = new SocketListener(fabric);
        server.listeners.Add(listener);
        if (activated)
          await listener.StartFromListenerAsync(options.ListenSockets[index], server.handler, cancellationToken).ConfigureAwait(false);
        else
          await listener.StartAsync(endpoint, server.handler, cancellationToken).ConfigureAwait(false);
      }
      return server;
    }
    catch
    {
      await server.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>Restores a backup to a new data directory.</summary>
  public static Task RestoreAsync(string backup, string dataDirectory, CancellationToken cancellationToken = default)
      => BlobDatabase.RestoreAsync(backup, dataDirectory, cancellationToken);

  /// <summary>Stops the listeners, drains sessions and releases the data directory.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    await stopping.CancelAsync().ConfigureAwait(false);
    foreach (var listener in listeners)
      await listener.DisposeAsync().ConfigureAwait(false);
    await handler.DrainAsync().ConfigureAwait(false);
    try { await maintenance.ConfigureAwait(false); }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    finally
    {
      stopping.Dispose();
      database.Dispose();
    }
  }
}

internal sealed class BlobHandler(BlobDatabase database, BlobUsers users, int maxUploads) : ISocketPeerHandler
{
  readonly BlobService service = new(database);
  internal readonly ConcurrentDictionary<SocketPeer, BlobSession> Connections = new();
  readonly ConcurrentDictionary<SocketPeer, Task> closing = new();

  public async ValueTask OnConnectedAsync(SocketPeer peer, CancellationToken cancellationToken)
  {
    var user = await users.FindAsync(peer.RemoteNodeId, cancellationToken).ConfigureAwait(false)
        ?? throw new UnauthorizedAccessException();
    Connections[peer] = new BlobSession(user.Name, user.IsAdmin, user.CanCreate, maxUploads);
  }

  public async ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken cancellationToken)
  {
    if (!Connections.TryGetValue(peer, out var session))
      return SocketResponse.Failed(SocketProtocolError.ConnectionClosed, "Connection closed.");
    using var activity = database.Enter();
    try
    {
      return await service.InvokeAsync(session, request, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception error)
    {
      var code = WireErrors.CodeOf(error);
      if (code == SocketProtocolError.HandlerFailed)
        database.Logger.LogError($"Failed blob operation {request.Operation}.", error);
      return SocketResponse.Failed(code, code == SocketProtocolError.HandlerFailed ? "Storage operation failed." : error.Message);
    }
  }

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken cancellationToken)
  {
    if (!Connections.TryGetValue(peer, out var session))
      return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.ConnectionClosed, "Connection closed."));
    using var activity = database.Enter();
    try { return ValueTask.FromResult(service.ReadExtent(session, request)); }
    catch (Exception error) { return ValueTask.FromResult(SocketStreamResponse.Failed(WireErrors.CodeOf(error), error.Message)); }
  }

  public ValueTask OnDisconnectedAsync(SocketPeer peer, Exception exception)
  {
    if (Connections.TryRemove(peer, out var session))
    {
      closing[peer] = CloseAsync(peer, session);
      _ = ForgetAsync(peer);
    }
    return ValueTask.CompletedTask;
  }

  async Task ForgetAsync(SocketPeer peer)
  {
    try { await closing[peer].ConfigureAwait(false); }
    finally { closing.TryRemove(peer, out _); }
  }

  async Task CloseAsync(SocketPeer peer, BlobSession session)
  {
    await peer.WaitForHandlersAsync().ConfigureAwait(false);
    using var activity = database.Enter();
    try { session.Dispose(); }
    catch (Exception error) { database.Logger.LogError("Closing a blob session failed.", error); }
  }

  internal async Task DrainAsync()
  {
    foreach (var peer in Connections.Keys)
      await OnDisconnectedAsync(peer, null).ConfigureAwait(false);
    await Task.WhenAll(closing.Values).ConfigureAwait(false);
  }
}
