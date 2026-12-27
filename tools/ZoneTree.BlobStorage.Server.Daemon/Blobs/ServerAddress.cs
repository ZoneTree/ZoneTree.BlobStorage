using System.Net;
using System.Net.Sockets;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Where a command finds a server, and what the server asks of a connection.</summary>
/// <param name="Host">The host for TCP; null if there is only a socket.</param>
/// <param name="Port">The port for TCP.</param>
/// <param name="Socket">The path of a Unix socket, which replaces TCP; null for none.</param>
/// <param name="AllowUnencryptedTcp">Whether to connect without TLS outside loopback.</param>
/// <param name="UseTls">Whether to use TLS on loopback too.</param>
/// <param name="PeerLogin">Whether the Linux account logs in without a password.</param>
internal sealed record ServerAddress(string Host, int Port, string Socket = null, bool AllowUnencryptedTcp = false, bool UseTls = false, bool PeerLogin = false)
{
  /// <summary>The address of the server with a configuration on this machine: its Unix socket if it has one, unless TCP is asked for.</summary>
  internal static ServerAddress Of(DaemonConfig config, string root, bool tcpOnly)
  {
    var endpoints = config.EndPoints(root);
    var socket = tcpOnly ? null : endpoints.OfType<UnixDomainSocketEndPoint>().FirstOrDefault();
    var tcp = endpoints.OfType<IPEndPoint>().FirstOrDefault();
    if (tcp == null && socket == null)
      throw new ArgumentException("The configuration has no TCP listener.");
    return new(tcp?.Address.ToString() switch { "0.0.0.0" => "127.0.0.1", "::" => "::1", var host => host }, tcp?.Port ?? 0, socket?.ToString(),
        AllowUnencryptedTcp: socket == null && config.AllowUnencryptedTcp,
        UseTls: socket == null && (config.Certificate != null || config.TlsPfx != null),
        PeerLogin: socket != null && config.UnixPeerLogins);
  }

  public override string ToString() => Socket ?? Host;
}
