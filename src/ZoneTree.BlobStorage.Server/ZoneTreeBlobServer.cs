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

public sealed class ZoneTreeBlobServerOptions
{
  public required string DataDirectory { get; init; }
  public required IReadOnlyList<ZoneTreeBlobUser> Users { get; init; }
  public IReadOnlyList<EndPoint> EndPoints { get; init; } = [new IPEndPoint(IPAddress.Loopback, 7800)];
  public X509Certificate2 TlsCertificate { get; init; }
  public int MaxConnections { get; init; } = 1024;
  public int MaxUploadsPerConnection { get; init; } = 128;
  public BlobStorageOptions Storage { get; init; } = new();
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
  int disposed;

  ZoneTreeBlobServer(ZoneTreeBlobServerOptions options, BlobUsers users)
  {
    database = new BlobDatabase(options.DataDirectory, options.Storage, options.Logger);
    handler = new BlobHandler(database, users, options.MaxUploadsPerConnection);
    maintenance = database.MaintainAsync(stopping.Token);
  }

  public IReadOnlyList<EndPoint> LocalEndPoints => listeners.Select(l => l.LocalEndPoint).ToArray();
  internal BlobDatabase Database => database;
  public int ConnectionCount => handler.Connections.Count;

  public static async ValueTask<ZoneTreeBlobServer> StartAsync(ZoneTreeBlobServerOptions options, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);
    if (options.EndPoints.Count == 0 || options.Users.Count == 0)
      throw new ArgumentException("At least one endpoint and user are required.", nameof(options));
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxConnections);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxUploadsPerConnection);
    if (options.TlsCertificate is { HasPrivateKey: false })
      throw new ArgumentException("The TLS certificate requires a private key.");
    var users = new BlobUsers(options.Users);
    var auth = new ScramServerAuthenticator(users);
    var server = new ZoneTreeBlobServer(options, users);
    try
    {
      foreach (var endpoint in options.EndPoints)
      {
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
    database.Enter();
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
    finally { database.Leave(); }
  }

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken cancellationToken)
  {
    if (!Connections.TryGetValue(peer, out var session))
      return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.ConnectionClosed, "Connection closed."));
    database.Enter();
    try { return ValueTask.FromResult(service.ReadExtent(session, request)); }
    catch (Exception error) { return ValueTask.FromResult(SocketStreamResponse.Failed(WireErrors.CodeOf(error), error.Message)); }
    finally { database.Leave(); }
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
    database.Enter();
    try { session.Dispose(); }
    catch (Exception error) { database.Logger.LogError("Closing a blob session failed.", error); }
    finally { database.Leave(); }
  }

  internal async Task DrainAsync()
  {
    foreach (var peer in Connections.Keys)
      await OnDisconnectedAsync(peer, null).ConfigureAwait(false);
    await Task.WhenAll(closing.Values).ConfigureAwait(false);
  }
}
