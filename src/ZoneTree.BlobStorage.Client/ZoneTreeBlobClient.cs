using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using PureGate.Socket.Fabric;
using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using PureGate.Socket.Transport;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Client;

/// <summary>Connection and login settings for one server.</summary>
public sealed class ZoneTreeBlobClientOptions
{
  /// <summary>TCP address or DNS name used for connection and TLS certificate validation.</summary>
  public string Host { get; init; } = "127.0.0.1";
  /// <summary>TCP port, defaulting to 7800.</summary>
  public int Port { get; init; } = 7800;
  /// <summary>Unix socket path. When supplied, it replaces the TCP endpoint.</summary>
  public string UnixSocket { get; init; }
  /// <summary>Case-sensitive name of the server account.</summary>
  public required string UserName { get; init; }
  /// <summary>Password for SCRAM. Omit for a Unix peer login or a certificate-only account.</summary>
  public string Password { get; init; }
  /// <summary>Client certificate with private key. Implies TLS.</summary>
  public X509Certificate2 TlsClientCertificate { get; init; }
  /// <summary>Private CA to trust for the server in place of system roots. Host validation still applies.</summary>
  public X509Certificate2 TlsRootCertificate { get; init; }
  /// <summary>Request TLS even on loopback. Remote TCP hosts automatically use TLS.</summary>
  public bool UseTls { get; init; }
  /// <summary>Time allowed for the authentication handshake.</summary>
  public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>One authenticated connection shared by concurrent blob operations.</summary>
public sealed partial class ZoneTreeBlobClient
{
  readonly SocketClient socket;
  readonly UploadStreams uploads;
  internal SocketPeer Peer { get; }
  internal BackgroundWork Work { get; } = new("blob client", new ConsoleLogger(), TimeSpan.FromSeconds(10));
  /// <summary>The requests that batch downloads and batch uploads may have under way beyond the first of each, all together.</summary>
  internal SemaphoreSlim BatchesAhead { get; } = new(16);
  int disposed;

  ZoneTreeBlobClient(SocketClient socket, SocketPeer peer, UploadStreams uploads)
  {
    this.socket = socket;
    this.uploads = uploads;
    Peer = peer;
    Maintenance = new(token => CallAsync(WireMaintenance.Status, WireTarget.None, default, token),
        (request, token) => CallAsync(WireMaintenance.Execute, WireTarget.None, request, token));
  }

  /// <summary>Opens an authenticated connection. The caller owns the returned client.</summary>
  public static async ValueTask<ZoneTreeBlobClient> ConnectAsync(ZoneTreeBlobClientOptions options, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.UserName);
    var local = !string.IsNullOrEmpty(options.UnixSocket);
    if (!local && options.TlsClientCertificate == null)
      ArgumentException.ThrowIfNullOrEmpty(options.Password);
    if (options.TlsClientCertificate is { HasPrivateKey: false })
      throw new ArgumentException("The TLS client certificate requires a private key.");
    if (local && (options.TlsClientCertificate != null || options.TlsRootCertificate != null || options.UseTls))
      throw new ArgumentException("TLS options require a TCP connection.");
    EndPoint endpoint = local
        ? new UnixDomainSocketEndPoint(options.UnixSocket)
        : IPAddress.TryParse(options.Host, out var address) ? new IPEndPoint(address, options.Port) : new DnsEndPoint(options.Host, options.Port);
    var tls = options.UseTls || options.TlsClientCertificate != null || options.TlsRootCertificate != null ||
        endpoint is IPEndPoint ip && !IPAddress.IsLoopback(ip.Address)
        || endpoint is DnsEndPoint && options.Host != "localhost";
    var fabric = new SocketFabricOptions
    {
      NodeId = options.UserName,
      Codec = WireCodec.Shared,
      OptimizeLocalRequests = true,
      MaxDecompressedPayloadSizeBytes = WireBlobs.MaxMessageBytes,
      HandlerLanes = WireBlobs.HandlerLanes,
      StreamIdleTimeout = WireBlobs.StreamIdleTimeout,
      RequestTimeout = Timeout.InfiniteTimeSpan,
      HandshakeTimeout = options.ConnectTimeout,
      Authenticator = string.IsNullOrEmpty(options.Password) ? NoSocketAuthenticator.Shared : new ScramClientAuthenticator(options.UserName, options.Password),
      StreamFilter = tls ? ClientTls(options) : NoSocketStreamFilter.Shared
    };
    var uploads = new UploadStreams();
    var socket = new SocketClient(endpoint, uploads, fabric);
    try
    {
      var peer = await socket.GetPeerAsync(cancellationToken).ConfigureAwait(false);
      return new ZoneTreeBlobClient(socket, peer, uploads);
    }
    catch (SocketProtocolException error) when (error.ErrorCode == SocketProtocolError.Unauthorized)
    {
      await socket.DisposeAsync().ConfigureAwait(false);
      throw new UnauthorizedAccessException("Blob server authentication failed.", error);
    }
    catch
    {
      await socket.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  static TlsSocketStreamFilter ClientTls(ZoneTreeBlobClientOptions options)
  {
    var client = options.TlsClientCertificate == null ? null :
        SslStreamCertificateContext.Create(options.TlsClientCertificate, null, offline: true);
    return new(_ => new SslClientAuthenticationOptions
    {
      TargetHost = options.Host,
      ClientCertificateContext = client,
      CertificateChainPolicy = options.TlsRootCertificate == null ? null : new X509ChainPolicy
      {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { options.TlsRootCertificate },
        RevocationMode = X509RevocationMode.NoCheck,
        DisableCertificateDownloads = true
      }
    }, _ => throw new NotSupportedException());
  }

  internal async Task<TReply> CallAsync<TTarget, TRequest, TReply>(WireCall<TRequest, TReply> call, TTarget target,
      TRequest fields, CancellationToken cancellationToken) where TTarget : IWireMessage
  {
    var content = call.Content?.Invoke(fields) ?? default;
    var reply = content.Length is >= 80 * 1024 and <= WireBlobs.MaximumPieceBytes
        ? await uploads.SendAsync(Peer, call.Name, call.Message(target, call.WithContent(fields, default)), content, cancellationToken).ConfigureAwait(false)
        : await Peer.RequestAsync(call.Service, call.Name, call.Message(target, fields), cancellationToken).ConfigureAwait(false);
    if (!reply.Succeeded)
      throw WireErrors.From(reply.ErrorCode, reply.ErrorMessage);
    return call.ReadReply(reply.Payload);
  }

  /// <summary>Opens a download. A small range comes with the reply, in a pooled buffer the layout then owns.</summary>
  internal async Task<BlobLayout> OpenDownloadAsync<TTarget, TRequest>(WireCall<TRequest, BlobLayout> call, TTarget target,
      TRequest fields, CancellationToken cancellationToken) where TTarget : IWireMessage
  {
    SharedBuffer reply;
    try
    {
      reply = await Peer.RequestAsync<WireMessage<(TTarget, TRequest, WireCall<TRequest, BlobLayout>)>, SharedBuffer>(
          call.Service, call.Name, call.Message(target, fields), cancellationToken).ConfigureAwait(false);
    }
    catch (SocketProtocolException error)
    {
      throw WireErrors.From(error.ErrorCode, error.Message);
    }
    try
    {
      var layout = call.ReadReply(reply.Memory);
      if (layout.HoldsBytes)
        layout.Buffer = reply.Share();
      return layout;
    }
    finally { reply.Dispose(); }
  }

  /// <inheritdoc/>
  public Task SyncWalAsync(CancellationToken cancellationToken = default)
      => CallAsync(WireBlobCalls.SyncWal, WireTarget.None, default, cancellationToken);

  /// <summary>Controls metadata and volume maintenance on the connected server. Requires administrator access.</summary>
  public BlobMaintenance Maintenance { get; }

  /// <summary>Creates a named backup on the server. Requires administrator access.</summary>
  public Task BackupAsync(string name, CancellationToken cancellationToken = default)
      => CallAsync(WireBlobCalls.Backup, WireTarget.None, name, cancellationToken);

  /// <summary>Stops the server after a grace period. Returns the number of busy connections at timeout.</summary>
  /// <remarks>Requires administrator access. Cancellation stops waiting, leaving the server draining.</remarks>
  public Task<int> DrainAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
  {
    if (timeout < TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(timeout));
    return CallAsync(WireBlobCalls.Drain, WireTarget.None, timeout?.Ticks ?? -1, cancellationToken);
  }

  /// <summary>Stops background work and closes the connection.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    await Work.StopAsync().ConfigureAwait(false);
    await socket.DisposeAsync().ConfigureAwait(false);
  }
}
