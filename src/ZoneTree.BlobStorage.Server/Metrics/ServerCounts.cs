using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using PureGate.Socket.Observability;
using PureGate.Socket.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>What the requests of containers moved since startup.</summary>
internal readonly record struct BlobTraffic(long Uploads, long Downloads, long Deletes, long BytesWritten, long BytesRead)
{
  public static BlobTraffic operator +(BlobTraffic a, BlobTraffic b) => new(a.Uploads + b.Uploads, a.Downloads + b.Downloads,
      a.Deletes + b.Deletes, a.BytesWritten + b.BytesWritten, a.BytesRead + b.BytesRead);
}

/// <summary>What background work and backups did since startup.</summary>
internal sealed class WorkCounts
{
  internal long Rounds;
  internal long FailedContainers;
  internal long CompactedVolumes;
  internal long MovedBytes;
  internal long ExpiredStages;
  internal long ExpiredBlobs;
  internal long ExpiredVersions;
  internal long ExpiredUploads;
  internal long Backups;
  internal long FailedBackups;
  internal long BackupBytes;
  internal long LastBackupMilliseconds;

  /// <summary>When the last backup completed, in seconds since 1970; zero for none.</summary>
  internal long LastBackup;

  /// <summary>When a client last completed a backup it pulled, in seconds since 1970; zero for never.</summary>
  internal long LastPulled;
}

/// <summary>Connections accepted since startup, and those that ended before their login did, by what ended them.</summary>
internal sealed class ConnectionCounts : ISocketObserver
{
  internal static readonly string[] Reasons = ["login", "limit", "tls", "timeout", "closed", "other"];
  readonly long[] refused = new long[Reasons.Length];
  long opened;

  internal long Opened => Interlocked.Read(ref opened);
  internal void Open() => Interlocked.Increment(ref opened);
  internal IEnumerable<(string Reason, long Count)> Refused() => Reasons.Select((reason, i) => (reason, Interlocked.Read(ref refused[i])));

  // The overload for other endpoints ends here too.
  void ISocketObserver.PeerAcceptFailed(IPEndPoint remoteEndPoint, Exception exception)
  {
    // The server closed its listener, and refused nobody.
    if (exception is ObjectDisposedException)
      return;
    var reason = exception switch
    {
      SocketProtocolException { ErrorCode: SocketProtocolError.Unauthorized } or UnauthorizedAccessException => "login",
      SocketProtocolException { ErrorCode: SocketProtocolError.Overloaded } => "limit",
      AuthenticationException => "tls",
      SocketException { SocketErrorCode: SocketError.TimedOut } => "timeout",
      SocketProtocolException { ErrorCode: SocketProtocolError.ConnectionClosed } or IOException => "closed",
      _ => "other"
    };
    Interlocked.Increment(ref refused[Array.IndexOf(Reasons, reason)]);
  }
}
