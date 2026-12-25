using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using PureGate.Socket.Fabric;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Client;

public sealed class ZoneTreeBlobClientOptions
{
  public string Host { get; init; } = "127.0.0.1";
  public int Port { get; init; } = 7800;
  public string UnixSocket { get; init; }
  public required string UserName { get; init; }
  public required string Password { get; init; }
  public bool UseTls { get; init; }
  public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>One authenticated connection shared by concurrent blob operations.</summary>
public sealed partial class ZoneTreeBlobClient
{
  readonly SocketClient socket;
  internal SocketPeer Peer { get; }
  internal BackgroundWork Work { get; } = new("blob client", new ConsoleLogger(), TimeSpan.FromSeconds(10));
  int disposed;

  ZoneTreeBlobClient(SocketClient socket, SocketPeer peer)
  {
    this.socket = socket;
    Peer = peer;
  }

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
      RequestTimeout = Timeout.InfiniteTimeSpan,
      HandshakeTimeout = options.ConnectTimeout,
      Authenticator = new ScramClientAuthenticator(options.UserName, options.Password),
      StreamFilter = tls ? new TlsSocketStreamFilter(_ => new SslClientAuthenticationOptions { TargetHost = options.Host },
          _ => throw new NotSupportedException()) : NoSocketStreamFilter.Shared
    };
    var socket = new SocketClient(endpoint, null, fabric);
    try
    {
      var peer = await socket.GetPeerAsync(cancellationToken).ConfigureAwait(false);
      return new ZoneTreeBlobClient(socket, peer);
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
    var reply = await Peer.RequestAsync(call.Service, call.Name, call.Message(target, fields), cancellationToken).ConfigureAwait(false);
    if (!reply.Succeeded)
      throw WireErrors.From(reply.ErrorCode, reply.ErrorMessage);
    return call.ReadReply(reply.Payload);
  }

  /// <summary>Creates a named backup on the server. Requires administrator access.</summary>
  public Task BackupAsync(string name, CancellationToken cancellationToken = default)
      => CallAsync(WireBlobCalls.Backup, WireTarget.None, name, cancellationToken);

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    await Work.StopAsync().ConfigureAwait(false);
    await socket.DisposeAsync().ConfigureAwait(false);
  }
}
