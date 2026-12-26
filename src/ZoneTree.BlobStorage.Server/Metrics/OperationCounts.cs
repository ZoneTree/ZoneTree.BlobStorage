using System.Collections.Frozen;
using System.Diagnostics;
using PureGate.Socket.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The requests of one operation: how long those that succeeded took, and how many failed with each error. The names of
/// operations and errors are fixed, so nothing a client sends can add a series.
/// </summary>
internal sealed class OperationCounts(string name)
{
  internal const string Succeeds = "ok";
  const string Argument = "argument";

  static readonly string[] Errors =
  [
    SocketProtocolError.HandlerFailed, "corrupt", "quota", "condition", "container_missing", "container_exists", "blob_missing",
    "upload_missing", Argument, "invalid", SocketProtocolError.Unauthorized, SocketProtocolError.Cancelled,
    SocketProtocolError.ConnectionClosed, SocketProtocolError.Timeout, SocketProtocolError.Overloaded,
    SocketProtocolError.PayloadTooLarge, SocketProtocolError.ProtocolError, SocketProtocolError.UnsupportedOperation
  ];

  // A series that starts at one hides its first event from a rate. These report zero from the first request on.
  const int Announced = 2;

  static readonly FrozenDictionary<string, int> Places = Errors.Select((code, place) => KeyValuePair.Create(code, place))
      .Append(new("range", Array.IndexOf(Errors, Argument))).Append(new("null", Array.IndexOf(Errors, Argument)))
      .ToFrozenDictionary(StringComparer.Ordinal);

  readonly long[] failures = new long[Errors.Length];

  internal string Name => name;
  internal LatencyHistogram Durations { get; } = new();

  internal void Succeeded(long started) => Durations.Record(started);

  /// <summary>Counts a failure. A code that is not the server's own, as one a peer sent, counts as a failed handler.</summary>
  internal void Failed(string code) => Interlocked.Increment(ref failures[Places.GetValueOrDefault(code ?? string.Empty)]);

  internal static string CodeOf(Exception error) => error is SocketProtocolException protocol ? protocol.ErrorCode : WireErrors.CodeOf(error);

  /// <summary>The number of requests with each result, once there was a request.</summary>
  internal IEnumerable<(string Result, long Count)> Results()
  {
    var succeeded = Durations.Count;
    var failed = new long[failures.Length];
    for (var i = 0; i < failed.Length; ++i)
      failed[i] = Interlocked.Read(ref failures[i]);
    if (succeeded == 0 && failed.All(static count => count == 0))
      yield break;
    yield return (Succeeds, succeeded);
    for (var i = 0; i < failed.Length; ++i)
      if (i < Announced || failed[i] != 0)
        yield return (Errors[i], failed[i]);
  }
}

/// <summary>A stream of a request, counted once it ends.</summary>
internal readonly struct StreamCount(OperationCounts operation, long started)
{
  /// <summary>Counts the stream: its error if it failed, or as cancelled if its reader left before its end.</summary>
  internal void End(string error, bool complete)
  {
    if (error == null && complete)
      operation?.Succeeded(started);
    else
      operation?.Failed(error ?? SocketProtocolError.Cancelled);
  }
}
