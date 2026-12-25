namespace ZoneTree.BlobStorage.Protocol;

/// <summary>
/// Lets one holder in at a time, which may wait on other work while it holds the gate, as a lock may not. A holder
/// lets the next one in by disposing what <see cref="EnterAsync"/> returned. A holder that enters again waits for
/// itself.
/// </summary>
/// <remarks>
/// The gate is not disposable: it is only waited on asynchronously, or tried without waiting, so its semaphore never
/// makes a wait handle, and a disposed one would leave the holders that wait for it waiting.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "The semaphore is only waited on asynchronously or tried without waiting, so it holds no handle, and disposing it would strand its waiters.")]
internal sealed class AsyncGate
{
  readonly SemaphoreSlim Semaphore = new(1, 1);

  internal async ValueTask<Held> EnterAsync(CancellationToken cancellationToken = default)
  {
    await Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
    return new Held(Semaphore);
  }

  /// <summary>
  /// Enters the gate if no one holds it, without waiting, for a caller that would rather come back later than wait.
  /// </summary>
  /// <returns>Whether the caller holds the gate now, through <paramref name="held"/>.</returns>
  internal bool TryEnter(out Held held)
  {
    held = Semaphore.Wait(0) ? new Held(Semaphore) : default;
    return held.Holds;
  }

  /// <summary>The gate a holder holds, until it disposes it.</summary>
  internal readonly struct Held(SemaphoreSlim semaphore) : IDisposable
  {
    /// <summary>Whether this holds the gate; a default instance does not.</summary>
    internal bool Holds => semaphore != null;

    public void Dispose() => semaphore?.Release();
  }
}
