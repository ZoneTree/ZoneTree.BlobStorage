using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using PureGate.Socket.Fabric;
using PureGate.Socket.Protocol;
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
  /// <summary>Password used to prove the client's identity during the SCRAM handshake.</summary>
  public required string Password { get; init; }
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
    ArgumentException.ThrowIfNullOrEmpty(options.Password);
    EndPoint endpoint = !string.IsNullOrEmpty(options.UnixSocket)
        ? new UnixDomainSocketEndPoint(options.UnixSocket)
        : IPAddress.TryParse(options.Host, out var address) ? new IPEndPoint(address, options.Port) : new DnsEndPoint(options.Host, options.Port);
    var tls = options.UseTls || endpoint is IPEndPoint ip && !IPAddress.IsLoopback(ip.Address)
        || endpoint is DnsEndPoint && options.Host != "localhost";
    var fabric = new SocketFabricOptions
    {
      NodeId = options.UserName,
      Codec = WireCodec.Shared,
      OptimizeLocalRequests = true,
      MaxDecompressedPayloadSizeBytes = WireBlobs.MaxMessageBytes,
      HandlerLanes = WireBlobs.HandlerLanes,
      RequestTimeout = Timeout.InfiniteTimeSpan,
      HandshakeTimeout = options.ConnectTimeout,
      Authenticator = new ScramClientAuthenticator(options.UserName, options.Password),
      StreamFilter = tls ? new TlsSocketStreamFilter(_ => new SslClientAuthenticationOptions { TargetHost = options.Host },
          _ => throw new NotSupportedException()) : NoSocketStreamFilter.Shared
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

  /// <summary>Controls metadata maintenance on the connected server. Requires administrator access.</summary>
  public BlobMaintenance Maintenance { get; }

  /// <summary>Creates a named backup on the server. Requires administrator access.</summary>
  public Task BackupAsync(string name, CancellationToken cancellationToken = default)
      => CallAsync(WireBlobCalls.Backup, WireTarget.None, name, cancellationToken);

  /// <summary>Stops background work and closes the connection.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    await Work.StopAsync().ConfigureAwait(false);
    await socket.DisposeAsync().ConfigureAwait(false);
  }
}
