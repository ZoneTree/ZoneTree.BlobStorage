namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// The reads a download runs ahead of its reader: the bytes of the next segments of its range, several at once, given in
/// the order of the range. A read the reader stopped waiting for stays first, so the reader gets it next, and a read that
/// failed fails every wait for it. The reads end once: those in flight are cancelled, and waited for.
/// </summary>
internal sealed class BlobReadAhead : IAsyncDisposable
{
  // The segments read ahead of the one the reader gets.
  const int Depth = 4;

  readonly IAsyncEnumerator<BlobSegment> Segments;
  readonly Func<BlobSegment, CancellationToken, Task<byte[]>> Read;
  readonly Queue<(BlobSegment Segment, Task<byte[]> Bytes)> Reading = new();
  readonly CancellationTokenSource Ending = new();
  readonly CancellationToken EndingToken;
  readonly Lock Gate = new();
  // The move to the next segment in flight, which a reader that stopped waiting finds again.
  Task<bool> moving;
  // The reader's wait in progress, which the end waits for before it ends the reads it uses.
  Task waiting;
  bool segmentsEnded;
  bool ending;
  int disposed;

  /// <param name="segments">The segments of the range, read with a token that the end cancels.</param>
  /// <param name="read">Reads the bytes of a segment, with a token that the end cancels.</param>
  internal BlobReadAhead(Func<CancellationToken, IAsyncEnumerable<BlobSegment>> segments, Func<BlobSegment, CancellationToken, Task<byte[]>> read)
  {
    EndingToken = Ending.Token;
    Segments = segments(EndingToken).GetAsyncEnumerator(EndingToken);
    Read = read;
  }

  /// <summary>The next segment with its bytes, or null once the range ended; one reader at a time.</summary>
  /// <exception cref="ObjectDisposedException">The reads ended.</exception>
  internal Task<(BlobSegment Segment, byte[] Bytes)?> NextAsync(CancellationToken cancellationToken)
  {
    lock (Gate)
    {
      ObjectDisposedException.ThrowIf(ending, this);
      var next = NextCoreAsync(cancellationToken);
      waiting = next;
      return next;
    }
  }

  async Task<(BlobSegment Segment, byte[] Bytes)?> NextCoreAsync(CancellationToken cancellationToken)
  {
    while (Reading.Count < Depth && !segmentsEnded)
    {
      moving ??= Segments.MoveNextAsync().AsTask();
      var moved = await moving.WaitAsync(cancellationToken).ConfigureAwait(false);
      moving = null;
      if (!moved)
      {
        segmentsEnded = true;
        break;
      }
      var segment = Segments.Current;
      Reading.Enqueue((segment, Read(segment, EndingToken)));
    }
    if (Reading.Count == 0)
      return null;
    var (next, reading) = Reading.Peek();
    var bytes = await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
    Reading.Dequeue();
    return (next, bytes);
  }

  /// <summary>Begins the end at once: the reader's next wait fails, and the reads in flight are cancelled.</summary>
  internal void Cancel()
  {
    lock (Gate)
    {
      if (ending)
        return;
      ending = true;
    }
    Ending.Cancel();
  }

  /// <summary>Ends the reads: the reader's wait in progress and the reads in flight end first, then the segments.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    Cancel();
    Task wait;
    lock (Gate)
      wait = waiting;
    if (wait != null)
      await wait.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    foreach (var (_, reading) in Reading)
      await ((Task)reading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    Reading.Clear();
    if (moving != null)
      await ((Task)moving).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    try
    {
      await Segments.DisposeAsync().ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      // The segments ended with the read of a part's extents that failed.
    }
    Ending.Dispose();
  }
}
