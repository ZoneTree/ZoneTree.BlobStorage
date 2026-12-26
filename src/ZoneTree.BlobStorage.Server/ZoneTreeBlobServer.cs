using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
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
  /// <summary>
  /// Omit or set to null to load persisted accounts from <see cref="DataDirectory"/>.
  /// A list supplies all accounts for this run and leaves persisted accounts unchanged.
  /// Names are case-sensitive. An empty list requires anonymous access.
  /// </summary>
  public IReadOnlyList<ZoneTreeBlobUser> Users { get; init; }
  /// <summary>TCP and Unix socket listeners. A TCP port of zero selects an available port.</summary>
  public IReadOnlyList<EndPoint> EndPoints { get; init; } = [new IPEndPoint(IPAddress.Loopback, 7800)];
  /// <summary>Already listening sockets supplied by a service manager. Replaces EndPoints when nonempty. The server closes them on shutdown.</summary>
  public IReadOnlyList<Socket> ListenSockets { get; init; } = [];
  /// <summary>Allow TCP without TLS outside loopback. Cannot be combined with a server certificate.</summary>
  public bool AllowUnencryptedTcp { get; init; }
  /// <summary>Accept anonymous connections with only Everyone grants. Unix peer requirements still apply.</summary>
  public bool AllowAnonymousAccess { get; init; }
  /// <summary>Allow anonymous connections to create containers. Requires AllowAnonymousAccess.</summary>
  public bool AllowAnonymousContainerCreation { get; init; }
  /// <summary>Certificate with a private key for all TCP listeners. Required outside loopback by default.</summary>
  public X509Certificate2 TlsCertificate { get; init; }
  /// <summary>Client certificate policy for TCP. Disabled by default.</summary>
  public ZoneTreeBlobClientCertificateMode TlsClientCertificateMode { get; init; }
  /// <summary>Exclusive trust anchors for client certificates. The caller retains ownership.</summary>
  public X509Certificate2Collection TlsClientCertificateRoots { get; init; } = new();
  /// <summary>Bind Unix socket logins to the Linux peer's account name. Allows passwordless local login.</summary>
  public bool UnixPeerLogins { get; init; }
  /// <summary>Grace period for an administrative drain. Defaults to 30 seconds.</summary>
  public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);
  /// <summary>Limit on concurrent connections per listener.</summary>
  public int MaxConnections { get; init; } = 1024;
  internal const int DefaultMaxConcurrentHandlers = 256;
  /// <summary>General request handlers per connection, from 1 to 1024. Defaults to 256.</summary>
  public int MaxConcurrentHandlers { get; init; } = DefaultMaxConcurrentHandlers;
  /// <summary>Limit on active writes in pieces and on temporary uploads for each connection.</summary>
  public int MaxUploadsPerConnection { get; init; } = 128;
  /// <summary>Volume and maintenance settings.</summary>
  public BlobStorageOptions Storage { get; init; } = new();
  /// <summary>Location, schedule and retention of backups. By default they are created on request in the data directory.</summary>
  public BlobBackupOptions Backup { get; init; } = new();
  /// <summary>Other servers that this one backs up on a schedule, each to a directory of its own.</summary>
  public IReadOnlyList<BlobBackupPull> Pulls { get; init; } = [];
  /// <summary>
  /// Report sizes, traffic and quotas for each container too, under its name. Adds up to 13 series per container to the
  /// server's metrics. Off by default.
  /// </summary>
  public bool ContainerMetrics { get; init; }
  /// <summary>Receives diagnostics from the server.</summary>
  public IZoneTreeLogger Logger { get; init; } = new ConsoleLogger();
}

/// <summary>Hosts a single writable data directory over TCP and Unix sockets.</summary>
public sealed partial class ZoneTreeBlobServer : IAsyncDisposable
{
  internal static void ValidateHandlerCount(int count)
  {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count, nameof(ZoneTreeBlobServerOptions.MaxConcurrentHandlers));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 1024, nameof(ZoneTreeBlobServerOptions.MaxConcurrentHandlers));
  }

  readonly BlobDatabase database;
  readonly List<SocketListener> listeners = [];
  readonly CancellationTokenSource stopping = new();
  readonly Task maintenance;
  readonly Task backups;
  readonly Task pulls;
  readonly BlobHandler handler;
  readonly BlobUsers users;
  readonly ConnectionCounts connections = new();
  readonly BlobMetrics metrics;
  int disposed;

  ZoneTreeBlobServer(ZoneTreeBlobServerOptions options, BlobDatabase database)
  {
    this.database = database;
    Maintenance = new(database.Maintenance.StatusAsync, database.Maintenance.ExecuteAsync);
    Backups = new(database.Backups.ListAsync, database.Backups.ExecuteAsync);
    List<string> damaged = [];
    var accounts = options.Users ?? database.Metadata.ReadUsers(damaged.Add);
    foreach (var name in damaged)
      database.Logger.LogError($"The login '{name}' is damaged and cannot sign in. Create it again, or reset its password offline.");
    if (accounts.Count == 0 && damaged.Count == 0 && !options.AllowAnonymousAccess)
      throw new InvalidDataException("No persisted accounts. Call ZoneTreeBlobServer.InitializeAsync or supply Users.");
    users = new BlobUsers(database, accounts, persist: options.Users is null, connections,
        options.AllowAnonymousAccess ? ZoneTreeBlobUser.Anonymous(options.AllowAnonymousContainerCreation) : null);
    drainTimeout = options.DrainTimeout;
    handler = new BlobHandler(database, users, options.MaxUploadsPerConnection, RequestDrainAsync);
    BackupPull[] pulling = [.. options.Pulls.Select(pull => new BackupPull(pull, database.Metadata, database.Logger))];
    metrics = new BlobMetrics(this, database, users, connections, handler.Operations, options.ContainerMetrics, pulling);
    maintenance = database.MaintainAsync(stopping.Token);
    backups = database.Backups.RunScheduleAsync(stopping.Token);
    pulls = Task.WhenAll(pulling.Select(pull => pull.RunScheduleAsync(stopping.Token)));
  }

  /// <summary>Bound addresses, including the actual ports selected at startup.</summary>
  public IReadOnlyList<EndPoint> LocalEndPoints => listeners.Select(l => l.LocalEndPoint).ToArray();
  internal BlobDatabase Database => database;

  /// <summary>Waits for the shared write-ahead log to reach disk for all writes completed before this call.</summary>
  /// <remarks>Await the writes first. This covers all containers and does not make the writes atomic.</remarks>
  public Task SyncWalAsync(CancellationToken cancellationToken = default)
      => database.Maintenance.SyncWalAsync(cancellationToken);

  /// <summary>Controls metadata checkpoints, merges and blob volume compaction.</summary>
  public BlobMaintenance Maintenance { get; }

  /// <summary>Creates, lists, checks and deletes backups at the location in <see cref="ZoneTreeBlobServerOptions.Backup"/>.</summary>
  public BlobBackups Backups { get; }

  /// <summary>Number of active connections, including anonymous clients.</summary>
  public int ConnectionCount => handler.Connections.Count;

  /// <summary>
  /// Creates the first persisted administrator in a new or account-free storage directory.
  /// Call once before starting the server, including after restoring a backup without accounts.
  /// </summary>
  /// <param name="dataDirectory">The engine directory, which is the storage subdirectory of a daemon root.</param>
  /// <param name="administrator">An administrator whose SCRAM verifier and grants will be saved.</param>
  /// <param name="cancellationToken">Cancels initialization before the account write begins.</param>
  /// <exception cref="InvalidOperationException">The directory already has persisted accounts.</exception>
  public static Task InitializeAsync(string dataDirectory, ZoneTreeBlobUser administrator,
      CancellationToken cancellationToken = default) => InitializeAsync(dataDirectory, administrator, new(), cancellationToken);

  /// <summary>Initializes the account store with the same metadata settings used when serving it.</summary>
  [OverloadResolutionPriority(-1)] // Keep a positional default bound to the cancellation token.
  public static async Task InitializeAsync(string dataDirectory, ZoneTreeBlobUser administrator, BlobStorageOptions storage,
      CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(storage);
    ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
    ArgumentNullException.ThrowIfNull(administrator);
    if (!administrator.IsAdmin || administrator.IsDisabled)
      throw new ArgumentException("The first persisted account must be an enabled administrator.", nameof(administrator));
    cancellationToken.ThrowIfCancellationRequested();
    using var metadata = await BlobMetadata.OpenAsync(Path.GetFullPath(dataDirectory), storage: storage).ConfigureAwait(false);
    var damaged = false;
    if (metadata.ReadUsers(_ => damaged = true).Length != 0 || damaged)
      throw new InvalidOperationException("The storage directory already has persisted accounts.");
    cancellationToken.ThrowIfCancellationRequested();
    await metadata.SetUserAsync(administrator).ConfigureAwait(false);
  }

  /// <summary>Opens the storage directory exclusively, recovers pending changes and starts listening.</summary>
  public static async ValueTask<ZoneTreeBlobServer> StartAsync(ZoneTreeBlobServerOptions options, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);
    if (options.EndPoints.Count == 0 && options.ListenSockets.Count == 0)
      throw new ArgumentException("At least one endpoint is required.", nameof(options));
    if (options.Users is { Count: 0 } && !options.AllowAnonymousAccess)
      throw new ArgumentException("Supply at least one user or omit Users to use persisted accounts.", nameof(options));
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxConnections);
    ValidateHandlerCount(options.MaxConcurrentHandlers);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxUploadsPerConnection);
    ArgumentOutOfRangeException.ThrowIfLessThan(options.DrainTimeout, TimeSpan.Zero);
    CheckAuthentication(options);
    CheckPulls(options);
    if (options.TlsCertificate is { HasPrivateKey: false })
      throw new ArgumentException("The TLS certificate requires a private key.");
    cancellationToken.ThrowIfCancellationRequested();
    var database = await BlobDatabase.OpenAsync(options.DataDirectory, options.Storage, options.Logger,
        requireExisting: options.Users is null, options.Backup).ConfigureAwait(false);
    ZoneTreeBlobServer server = null;
    try
    {
      server = new ZoneTreeBlobServer(options, database);
      var auth = new ScramServerAuthenticator(server.users,
          certificateLogins: options.TlsClientCertificateMode == ZoneTreeBlobClientCertificateMode.VerifyFull);
      var unixAuth = new ScramServerAuthenticator(server.users, peerLogins: options.UnixPeerLogins, shared: auth);
      var tls = options.TlsCertificate == null ? null : TlsFilter(options);
      var activated = options.ListenSockets.Count != 0;
      var count = activated ? options.ListenSockets.Count : options.EndPoints.Count;
      for (var index = 0; index < count; ++index)
      {
        var endpoint = activated ? options.ListenSockets[index].LocalEndPoint : options.EndPoints[index];
        var local = endpoint is UnixDomainSocketEndPoint;
        if (!local && !options.AllowUnencryptedTcp && options.TlsCertificate == null && (endpoint is not IPEndPoint ip || !IPAddress.IsLoopback(ip.Address)))
          throw new ArgumentException("TCP endpoints outside loopback require TLS or AllowUnencryptedTcp.");
        var fabric = new SocketFabricOptions
        {
          NodeId = "ztblobd",
          Codec = WireCodec.Shared,
          OptimizeLocalRequests = true,
          MaxConnections = options.MaxConnections,
          MaxConcurrentHandlers = options.MaxConcurrentHandlers,
          MaxDecompressedPayloadSizeBytes = WireBlobs.MaxMessageBytes,
          HandlerLanes = WireBlobs.HandlerLanes,
          StreamIdleTimeout = WireBlobs.StreamIdleTimeout,
          Observer = server.connections,
          Authenticator = local ? unixAuth : auth,
          StreamFilter = local || tls == null ? NoSocketStreamFilter.Shared : tls
        };
        var listener = new SocketListener(fabric, local && options.UnixPeerLogins ? PeerLogins : null);
        server.listeners.Add(listener);
        if (activated)
          await listener.StartFromListenerAsync(options.ListenSockets[index], server.handler, cancellationToken).ConfigureAwait(false);
        else
          await listener.StartAsync(endpoint, server.handler, cancellationToken).ConfigureAwait(false);
      }
      server.listening.TrySetResult();
      return server;
    }
    catch
    {
      if (server == null)
        await database.DisposeAsync().ConfigureAwait(false);
      else
        await server.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  static void CheckPulls(ZoneTreeBlobServerOptions options)
  {
    HashSet<string> used = new(StringComparer.Ordinal) { (options.Backup?.Location ?? BlobBackupLocation.InDirectory(Path.Combine(options.DataDirectory, "backups"))).ToString() };
    foreach (var pull in options.Pulls)
    {
      ArgumentNullException.ThrowIfNull(pull, nameof(options));
      pull.Validate();
      if (!used.Add(pull.Options.Location.ToString()))
        throw new ArgumentException($"{pull.Options.Location} holds other backups. Each server needs a directory of its own.");
    }
  }

  /// <summary>Stops the listeners, drains sessions and releases the data directory.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    listening.TrySetCanceled();
    await stopping.CancelAsync().ConfigureAwait(false);
    database.Backups.Stop();
    Task active;
    lock (drainGate)
      active = drain;
    if (active != null)
      await active.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    foreach (var listener in listeners)
      await listener.DisposeAsync().ConfigureAwait(false);
    await users.StopAsync().ConfigureAwait(false);
    await handler.DrainAsync().ConfigureAwait(false);
    try { await Task.WhenAll(maintenance, backups, pulls).ConfigureAwait(false); }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    finally
    {
      stopping.Dispose();
      metrics.Dispose();
      await database.DisposeAsync().ConfigureAwait(false);
    }
  }
}

internal sealed class BlobHandler(BlobDatabase database, BlobUsers users, int maxUploads,
    Func<BlobSession, SocketRequest, Task<SocketResponse>> drain) : ISocketPeerHandler
{
  // Only opt in operations that finish with their request bytes and cancellation
  // registrations before returning. Put copies inline bytes or awaits volume I/O.
  // PureGate falls back to ordinary handling for overlap and requests over 4 KiB.
  public IReadOnlyList<(string Service, string Operation)> ScopedRequests { get; } =
  [
    (WireBlobs.Service, WireBlobs.Head),
    (WireBlobs.Service, WireBlobs.Put),
    (WireBlobs.Service, WireBlobs.Download),
    (WireBlobs.Service, WireBlobs.GetContainer),
    (WireBlobs.Service, WireBlobs.GetOrCreateContainer),
    (WireBlobs.Service, WireBlobs.ContainerProperties),
    (WireBlobs.Service, WireBlobs.Delete),
    (WireBlobs.Service, WireBlobs.Rename),
    (WireBlobs.ControlService, WireBlobs.LeaseDownload),
    (WireBlobs.ControlService, WireBlobs.ReleaseDownload),
    (WireBlobCalls.SyncWal.Service, WireBlobCalls.SyncWal.Name)
  ];

  readonly BlobService service = new(database, users, drain);
  internal IEnumerable<OperationCounts> Operations => service.Counts;
  internal ConcurrentDictionary<SocketPeer, BlobSession> Connections => users.Connections;
  readonly ConcurrentDictionary<SocketPeer, TaskCompletionSource> closing = new();

  public ValueTask OnConnectedAsync(SocketPeer peer, CancellationToken cancellationToken)
      => users.RegisterAsync(peer, maxUploads, cancellationToken);

  public async ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken cancellationToken)
  {
    var operation = service.Find(request.Service, request.Operation);
    var counts = operation.Counts;
    if (!Connections.TryGetValue(peer, out var session) || session.IsRevoked)
      return Refuse(counts, "Connection closed.");
    var tracked = operation != service.Drain;
    if (tracked && !session.Activity.TryBegin(users.Draining, request.Operation))
      return Refuse(counts, "The server is draining.");
    var started = Stopwatch.GetTimestamp();
    try
    {
      var response = await operation.Invoke(session, request, cancellationToken).ConfigureAwait(false);
      if (response.Succeeded)
        counts.Succeeded(started);
      else
      {
        counts.Failed(response.ErrorCode);
        if (tracked)
          session.Activity.End();
      }
      return response;
    }
    catch (Exception error)
    {
      if (tracked)
        session.Activity.End();
      counts.Failed(OperationCounts.CodeOf(error));
      var code = WireErrors.CodeOf(error);
      if (code == SocketProtocolError.HandlerFailed)
        database.Logger.LogError($"Failed blob operation {request.Operation}.", error);
      return SocketResponse.Failed(code, code == SocketProtocolError.HandlerFailed ? "Storage operation failed." : error.Message);
    }
  }

  static SocketResponse Refuse(OperationCounts counts, string message)
  {
    counts.Failed(SocketProtocolError.ConnectionClosed);
    return SocketResponse.Failed(SocketProtocolError.ConnectionClosed, message);
  }

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken cancellationToken)
  {
    var counts = service.Find(request.Service, request.Operation).Counts;
    if (!Connections.TryGetValue(peer, out var session) || session.IsRevoked)
      return ValueTask.FromResult(RefuseStream(counts, SocketProtocolError.ConnectionClosed, "Connection closed."));
    if (!session.Activity.TryBegin(users.Draining, request.Operation))
      return ValueTask.FromResult(RefuseStream(counts, SocketProtocolError.ConnectionClosed, "The server is draining."));
    try { return ValueTask.FromResult(service.OpenStream(session, request, new(counts, Stopwatch.GetTimestamp()))); }
    catch (Exception error)
    {
      session.Activity.End();
      return ValueTask.FromResult(RefuseStream(counts, WireErrors.CodeOf(error), error.Message));
    }
  }

  static SocketStreamResponse RefuseStream(OperationCounts counts, string code, string message)
  {
    counts.Failed(code);
    return SocketStreamResponse.Failed(code, message);
  }

  public ValueTask OnDisconnectedAsync(SocketPeer peer, Exception exception)
  {
    if (!Connections.TryGetValue(peer, out var session))
      return ValueTask.CompletedTask;
    session.Revoke();
    // Register the drain task before removing the connection. Shutdown must
    // always see the peer in at least one of the two collections.
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    if (closing.TryAdd(peer, closed))
      _ = CloseAsync(peer, closed);
    return ValueTask.CompletedTask;
  }

  async Task CloseAsync(SocketPeer peer, TaskCompletionSource closed)
  {
    try
    {
      if (!Connections.TryRemove(peer, out var session))
        return;
      await peer.WaitForHandlersAsync().ConfigureAwait(false);
      await session.DisposeAsync().ConfigureAwait(false);
    }
    catch (Exception error) { database.Logger.LogError("Closing a blob session failed.", error); }
    finally
    {
      closed.SetResult();
      closing.TryRemove(peer, out _);
    }
  }

  internal async Task DrainAsync()
  {
    foreach (var peer in Connections.Keys)
      await OnDisconnectedAsync(peer, null).ConfigureAwait(false);
    await Task.WhenAll(closing.Values.Select(closed => closed.Task)).ConfigureAwait(false);
  }
}
