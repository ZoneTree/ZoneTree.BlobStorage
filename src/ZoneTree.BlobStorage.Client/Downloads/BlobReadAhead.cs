using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Dataflow;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// One producer fetches up to four segments concurrently and publishes their bytes in order.
/// Both Stream.Read and Stream.ReadAsync consume the same buffer. Cancelling a reader leaves
/// its segment available for the next read. Disposing the download cancels the producer.
/// </summary>
internal sealed class BlobReadAhead : IAsyncDisposable
{
  const int Depth = 4;
  readonly Func<CancellationToken, IAsyncEnumerable<BlobSegment>> Segments;
  readonly Func<BlobSegment, CancellationToken, Task<RentedBuffer>> Read;
  readonly CancellationTokenSource Ending = new();
  readonly BufferBlock<(BlobSegment Segment, RentedBuffer Bytes)> Ready;
  readonly Lock Gate = new();
  Task producer;
  ExceptionDispatchInfo failure;
  bool ending;
  int disposed;

  internal BlobReadAhead(Func<CancellationToken, IAsyncEnumerable<BlobSegment>> segments, Func<BlobSegment, CancellationToken, Task<RentedBuffer>> read)
  {
    Segments = segments;
    Read = read;
    // Cancelling a BufferBlock would discard owned buffers before we can return them.
    Ready = new(new DataflowBlockOptions { BoundedCapacity = 1 });
  }

  void Start()
  {
    lock (Gate)
    {
      ObjectDisposedException.ThrowIf(ending, this);
      producer ??= ProduceAsync(Ending.Token);
    }
  }

  internal (BlobSegment Segment, RentedBuffer Bytes)? Next()
  {
    Start();
    try { return Ready.Receive(); }
    catch (InvalidOperationException) { return EndOfStream(); }
  }

  internal async ValueTask<(BlobSegment Segment, RentedBuffer Bytes)?> NextAsync(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    Start();
    try { return await Ready.ReceiveAsync(cancellationToken).ConfigureAwait(false); }
    catch (InvalidOperationException) { return EndOfStream(); }
  }

  // A completed buffer signals exhaustion after all earlier segments have been consumed.
  (BlobSegment, RentedBuffer)? EndOfStream()
  {
    failure?.Throw();
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    return null;
  }

  async Task ProduceAsync(CancellationToken token)
  {
    Queue<(BlobSegment Segment, Task<RentedBuffer> Bytes)> pending = new(Depth);
    try
    {
      await using var segments = Segments(token).GetAsyncEnumerator(token);
      var exhausted = false;
      while (true)
      {
        while (!exhausted && pending.Count + Ready.Count < Depth)
        {
          token.ThrowIfCancellationRequested();
          if (!await segments.MoveNextAsync().ConfigureAwait(false))
          {
            exhausted = true;
            break;
          }
          var segment = segments.Current;
          pending.Enqueue((segment, Read(segment, token)));
        }
        if (!pending.TryDequeue(out var next))
          break;
        var bytes = await next.Bytes.ConfigureAwait(false);
        // Complete releases a blocked sender without losing ownership on cancellation.
        if (!await Ready.SendAsync((next.Segment, bytes)).ConfigureAwait(false))
        {
          bytes.Dispose();
          break;
        }
      }
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      failure = ExceptionDispatchInfo.Capture(error);
    }
    finally
    {
      Ready.Complete();
      foreach (var (_, read) in pending)
      {
        await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (read.IsCompletedSuccessfully)
          (await read.ConfigureAwait(false)).Dispose();
      }
    }
  }

  internal void Cancel()
  {
    lock (Gate)
    {
      if (ending)
        return;
      ending = true;
    }
    Ready.Complete();
    Ending.Cancel();
  }

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    Cancel();
    try
    {
      if (producer != null)
        await producer.ConfigureAwait(false);
    }
    finally
    {
      while (Ready.TryReceive(out var unread))
        unread.Bytes.Dispose();
      Ending.Dispose();
    }
  }
}
