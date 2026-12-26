using System.Diagnostics;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Spaces what is sent so that it stays at a rate on average; at any rate for null.</summary>
internal sealed class RateLimit(long? bytesPerSecond)
{
  readonly Lock Gate = new();
  // When the bytes sent so far are through at the rate.
  long through = Stopwatch.GetTimestamp();

  internal async ValueTask WaitAsync(int bytes, CancellationToken token)
  {
    if (bytesPerSecond is not { } rate)
      return;
    TimeSpan wait;
    lock (Gate)
    {
      var now = Stopwatch.GetTimestamp();
      wait = through > now ? Stopwatch.GetElapsedTime(now, through) : TimeSpan.Zero;
      through = Math.Max(now, through) + (long)((double)bytes / rate * Stopwatch.Frequency);
    }
    if (wait > TimeSpan.Zero)
      await Task.Delay(wait, token).ConfigureAwait(false);
  }
}
