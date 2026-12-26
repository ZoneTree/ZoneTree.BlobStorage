using System.Diagnostics;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Writers share the flushes of a volume or of the metadata journal. Each batch covers only writes completed
/// before the flush starts.
/// </summary>
internal sealed class FlushCoalescer(Action flush, FlushCounts counts = null)
{
  // Keep the wait short and skip it entirely for bulk writes.
  const int GatherMilliseconds = 1;
  const int GatherBytes = 1024 * 1024;

  // WAL-protected writes have no caller waiting for the disk. Give them a
  // larger batch, but start immediately if a direct writer joins the batch.
  const int DeferredMilliseconds = 5;
  const int DeferredBytes = 8 * 1024 * 1024;

  readonly object Gate = new();
  bool running;
  bool direct;
  int waiting;
  long waitingBytes;
  volatile int targetWriters;
  internal bool Slow => targetWriters != 0;
  TaskCompletionSource next;

  internal Task FlushAsync(int length, bool deferred = false)
  {
    lock (Gate)
    {
      if (!running)
      {
        running = true;
        _ = Task.Run(Run);
      }
      ++waiting;
      waitingBytes += length;
      var firstDirect = !deferred && !direct;
      direct |= !deferred;
      if (firstDirect || (direct ? waiting == targetWriters || waitingBytes >= GatherBytes : waitingBytes >= DeferredBytes))
        Monitor.Pulse(Gate);
      return (next ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }
  }

  void Run()
  {
    while (true)
    {
      TaskCompletionSource batch;
      int count;
      lock (Gate)
      {
        // Give concurrent writers a chance to rejoin after a slow flush. Wait only
        // once so a drop in concurrency cannot keep an incomplete batch waiting.
        if (!direct && waitingBytes < DeferredBytes)
          Monitor.Wait(Gate, DeferredMilliseconds);
        else if (direct && waiting < targetWriters && waitingBytes < GatherBytes)
          Monitor.Wait(Gate, GatherMilliseconds);
        batch = next;
        next = null;
        count = waiting;
        waiting = 0;
        waitingBytes = 0;
        direct = false;
      }

      var start = Stopwatch.GetTimestamp();
      Exception failure = null;
      try { flush(); }
      catch (Exception error) { failure = error; }
      var slow = Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2 * GatherMilliseconds;
      if (failure == null)
        counts?.Durations.Record(start);
      else
        counts?.Failed();

      bool idle;
      lock (Gate)
      {
        // Estimate concurrency from the batch just flushed and writers that
        // arrived during it. A fast flush or a lone writer needs no delay.
        targetWriters = slow ? count + waiting : 0;
        idle = waiting == 0;
        if (idle)
          running = false;
      }
      if (failure == null)
        batch.SetResult();
      else
        batch.SetException(failure);
      if (idle)
        return;
    }
  }
}
