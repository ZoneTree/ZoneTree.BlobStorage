namespace ZoneTree.BlobStorage.Server;

/// <summary>Keep the database alive for embedded maintenance callers while the host drains.</summary>
internal sealed class BlobDatabaseMaintenance(BlobDatabase database)
{
  readonly Lock lifetime = new();
  readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  int active;
  bool closing;

  void Enter(CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    ObjectDisposedException.ThrowIf(!TryEnter(), this);
  }

  /// <summary>Keeps the database open until <see cref="Leave"/>; false once it closes.</summary>
  internal bool TryEnter()
  {
    lock (lifetime)
    {
      if (closing)
        return false;
      ++active;
      return true;
    }
  }

  internal void Leave()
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
    try { await database.Metadata.SyncAsync().ConfigureAwait(false); }
    finally { Leave(); }
  }

  internal Task<BlobMaintenanceStatus> StatusAsync(CancellationToken token)
  {
    Enter(token);
    try { return Task.FromResult(Status()); }
    finally { Leave(); }
  }

  /// <summary>The state of the metadata tree, for a caller that entered.</summary>
  internal BlobMaintenanceStatus Status()
  {
    var tree = database.Metadata.Tree.Maintenance;
    return new(tree.IsMerging || tree.IsBottomSegmentsMerging, tree.InMemoryRecordCount, tree.ReadOnlySegmentsCount,
        tree.DiskSegment.Length, tree.BottomSegments.Select(segment => segment.Length).ToArray());
  }

  internal async Task ExecuteAsync(MaintenanceRequest request, CancellationToken token)
  {
    request.Validate();
    Enter(token);
    try
    {
      var maintainer = database.Metadata.Maintainer;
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
          await CheckpointAsync(token).ConfigureAwait(false);
          break;
        case MaintenanceAction.CompactVolumes:
        case MaintenanceAction.Compact:
          // Include the relocated extents in the checkpoint. Retention runs on its own schedule.
          await database.RunRoundAsync(token, BlobDatabase.VolumeCompaction.Manual, sweep: false).ConfigureAwait(false);
          if (request.Action == MaintenanceAction.CompactVolumes)
            break;
          goto case MaintenanceAction.CompactMetadata;
        case MaintenanceAction.CompactMetadata:
          await CheckpointAsync(token).ConfigureAwait(false);
          goto case MaintenanceAction.MergeAll;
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
    var maintainer = database.Metadata.Maintainer;
    for (var round = 0; round < 100; ++round)
    {
      token.ThrowIfCancellationRequested();
      maintainer.EvictToDisk();
      await maintainer.WaitForBackgroundThreadsAsync().WaitAsync(token).ConfigureAwait(false);
      if (database.Metadata.Tree.Maintenance.ReadOnlySegmentsCount == 0)
        return;
    }
    throw new IOException("Metadata checkpoint could not drain the frozen segments.");
  }
}
