namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Makes a file's writes durable for many writers with as few flushes as it can: a writer whose write
/// completed waits for a flush that started after it, and every writer that arrives while one runs
/// shares the next.
/// </summary>
internal sealed class FlushCoalescer(Action flush)
{
  readonly Lock Gate = new();
  bool running;
  TaskCompletionSource next;

  /// <summary>Completes once a flush that started after the call ended.</summary>
  internal Task FlushAsync()
  {
    TaskCompletionSource batch;
    lock (Gate)
    {
      if (running)
        return (next ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
      running = true;
      batch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    _ = Task.Run(() => Run(batch));
    return batch.Task;
  }

  void Run(TaskCompletionSource batch)
  {
    while (true)
    {
      try
      {
        flush();
        batch.TrySetResult();
      }
      catch (Exception error)
      {
        batch.TrySetException(error);
      }
      lock (Gate)
      {
        batch = next;
        next = null;
        if (batch == null)
        {
          running = false;
          return;
        }
      }
    }
  }
}
