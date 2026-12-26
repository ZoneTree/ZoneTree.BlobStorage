using System.Diagnostics;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Writers share one flush per volume. Each waits for a flush that starts after its write completes.
/// </summary>
internal sealed class FlushCoalescer(Action flush)
{
  // Keep the wait short and skip it entirely for bulk writes.
  const int GatherMilliseconds = 1;
  const int GatherBytes = 1024 * 1024;

  readonly object Gate = new();
  bool running;
  int waiting;
  long waitingBytes;
  int targetWriters;
  TaskCompletionSource next;

  internal Task FlushAsync(int length)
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
      if (waiting == targetWriters || waitingBytes >= GatherBytes)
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
        if (waiting < targetWriters && waitingBytes < GatherBytes)
          Monitor.Wait(Gate, GatherMilliseconds);
        batch = next;
        next = null;
        count = waiting;
        waiting = 0;
        waitingBytes = 0;
      }

      var start = Stopwatch.GetTimestamp();
      try
      {
        flush();
        batch.SetResult();
      }
      catch (Exception error)
      {
        batch.SetException(error);
      }

      lock (Gate)
      {
        // Estimate concurrency from the batch just flushed and writers that
        // arrived during it. A fast flush or a lone writer needs no delay.
        var slow = Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2 * GatherMilliseconds;
        targetWriters = slow ? count + waiting : 0;
        if (waiting == 0)
        {
          running = false;
          return;
        }
      }
    }
  }
}
