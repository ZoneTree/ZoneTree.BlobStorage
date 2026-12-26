namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// The requests of a batch write under way, a few at once within what <see cref="ZoneTreeBlobClient.BatchesAhead"/>
/// leaves, and the results of those that are done, in the order they were added.
/// </summary>
/// <remarks>Its end cancels the requests still under way, and waits for them.</remarks>
internal sealed class BlobBatchRequests<TResult>(ZoneTreeBlobClient client, CancellationToken cancellationToken) : IAsyncDisposable
{
  const int Depth = 4;

  readonly CancellationTokenSource ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
  readonly SemaphoreSlim budget = client.BatchesAhead;
  readonly Queue<(Task<TResult[]> Results, bool Ahead, bool Exclusive)> running = new(Depth);
  readonly List<TResult> results = [];

  /// <summary>Sends a request once it has a place among those under way. Of the exclusive ones, one is under way at a time.</summary>
  internal async Task AddAsync(Func<CancellationToken, Task<TResult[]>> send, bool exclusive = false)
  {
    while (exclusive && running.Any(request => request.Exclusive))
      await CompleteFirstAsync().ConfigureAwait(false);
    // The only one under way needs none of the client's budget.
    while (running.Count == Depth || running.Count != 0 && !budget.Wait(0, CancellationToken.None))
      await CompleteFirstAsync().ConfigureAwait(false);
    var ahead = running.Count != 0;
    running.Enqueue((send(ending.Token), ahead, exclusive));
  }

  /// <summary>Adds results that need no request, in their place among the others.</summary>
  internal Task AddAsync(TResult[] known) => AddAsync(_ => Task.FromResult(known));

  /// <summary>Waits for every request, and returns the results of all.</summary>
  internal async Task<List<TResult>> CompleteAsync()
  {
    while (running.Count != 0)
      await CompleteFirstAsync().ConfigureAwait(false);
    return results;
  }

  async Task CompleteFirstAsync()
  {
    var (first, ahead, _) = running.Peek();
    await ((Task)first).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    running.Dequeue();
    if (ahead)
      budget.Release();
    results.AddRange(await first.ConfigureAwait(false));
  }

  public async ValueTask DisposeAsync()
  {
    if (running.Count != 0)
      await ending.CancelAsync().ConfigureAwait(false);
    foreach (var (rest, ahead, _) in running)
    {
      await ((Task)rest).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      if (ahead)
        budget.Release();
    }
    ending.Dispose();
  }
}
