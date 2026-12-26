using System.Diagnostics;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Spaces what is sent so that it stays at a rate on average; at any rate for null.</summary>
internal sealed class RateLimit(long? bytesPerSecond)
{
  const int MaximumRead = 256 * 1024;

  readonly Lock Gate = new();
  // When the bytes sent so far are through at the rate.
  long through = Stopwatch.GetTimestamp();

  /// <summary>Holds a stream to the rate. Its reader never waits long at once, which the sender of the stream could take for a dead one.</summary>
  internal Stream Limit(Stream content) => bytesPerSecond == null ? content : new Limited(content, this);

  sealed class Limited(Stream content, RateLimit rate) : StreamWrapper(content)
  {
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      var read = await Content.ReadAsync(buffer[..Math.Min(buffer.Length, MaximumRead)], cancellationToken).ConfigureAwait(false);
      await rate.WaitAsync(read, cancellationToken).ConfigureAwait(false);
      return read;
    }
  }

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
