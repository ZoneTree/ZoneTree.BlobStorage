namespace ZoneTree.BlobStorage.Server;

/// <summary>Keep the tree alive for embedded maintenance callers while the host drains.</summary>
internal sealed class BlobMetadataMaintenance(BlobMetadata metadata)
{
  readonly Lock lifetime = new();
  readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  int active;
  bool closing;

  void Enter(CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    lock (lifetime)
    {
      ObjectDisposedException.ThrowIf(closing, this);
      ++active;
    }
  }

  void Leave()
  {
    lock (lifetime)
      if (--active == 0 && closing)
        drained.TrySetResult();
  }

  internal Task StopAsync()
  {
    lock (lifetime)
    {
      closing = true;
      return active == 0 ? Task.CompletedTask : drained.Task;
    }
  }

  internal async Task SyncWalAsync(CancellationToken token)
  {
    Enter(token);
    try { await metadata.Tree.SyncWalAsync(token).ConfigureAwait(false); }
    finally { Leave(); }
  }

  internal Task<BlobMaintenanceStatus> StatusAsync(CancellationToken token)
  {
    Enter(token);
    try
    {
      var tree = metadata.Tree.Maintenance;
      return Task.FromResult(new BlobMaintenanceStatus(tree.IsMerging || tree.IsBottomSegmentsMerging,
          tree.InMemoryRecordCount, tree.ReadOnlySegmentsCount, tree.DiskSegment.Length,
          tree.BottomSegments.Select(segment => segment.Length).ToArray()));
    }
    finally { Leave(); }
  }

  internal async Task ExecuteAsync(MaintenanceRequest request, CancellationToken token)
  {
    request.Validate();
    Enter(token);
    try
    {
      var maintainer = metadata.Maintainer;
      switch (request.Action)
      {
        case MaintenanceAction.Evict:
          maintainer.EvictToDisk();
          break;
        case MaintenanceAction.Merge:
          maintainer.StartMerge();
          break;
        case MaintenanceAction.MergeRange:
          maintainer.StartBottomSegmentsMerge(request.From, request.To);
          break;
        case MaintenanceAction.Cancel:
          maintainer.TryCancelBackgroundThreads();
          break;
        case MaintenanceAction.Wait:
          await maintainer.WaitForBackgroundThreadsAsync().WaitAsync(token).ConfigureAwait(false);
          break;
        case MaintenanceAction.Checkpoint:
        case MaintenanceAction.Compact:
          await CheckpointAsync(token).ConfigureAwait(false);
          if (request.Action == MaintenanceAction.Compact)
            goto case MaintenanceAction.MergeAll;
          break;
        case MaintenanceAction.MergeAll:
          // ZoneTree provides a synchronous, retrying merge for this operation.
          await Task.Run(maintainer.MergeAllBottomSegments, token).ConfigureAwait(false);
          break;
      }
    }
    finally { Leave(); }
  }

  // As in ZoneTree.Sql, a merge already running can refuse the new request
  // and leave frozen segments behind. Bound retries on persistent failures.
  async Task CheckpointAsync(CancellationToken token)
  {
    var maintainer = metadata.Maintainer;
    for (var round = 0; round < 100; ++round)
    {
      token.ThrowIfCancellationRequested();
      maintainer.EvictToDisk();
      await maintainer.WaitForBackgroundThreadsAsync().WaitAsync(token).ConfigureAwait(false);
      if (metadata.Tree.Maintenance.ReadOnlySegmentsCount == 0)
        return;
    }
    throw new IOException("Metadata checkpoint could not drain the frozen segments.");
  }
}
