namespace ZoneTree.BlobStorage.Protocol;

/// <summary>
/// Lets one holder in at a time, which may wait on other work while it holds the gate, as a lock may not. A holder
/// lets the next one in by disposing what <see cref="EnterAsync"/> returned. A holder that enters again waits for
/// itself.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "Only asynchronous waits are used. The semaphore never creates a native wait handle.")]
internal sealed class AsyncGate
{
  readonly SemaphoreSlim Semaphore = new(1, 1);

  internal async ValueTask<Held> EnterAsync(CancellationToken cancellationToken = default)
  {
    await Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
    return new Held(Semaphore);
  }

  /// <summary>The gate a holder holds, until it disposes it.</summary>
  internal readonly struct Held(SemaphoreSlim semaphore) : IDisposable
  {
    public void Dispose() => semaphore.Release();
  }
}
