namespace ZoneTree.BlobStorage;

/// <summary>Current state of the shared ZoneTree metadata tree. Bottom segments are ordered newest first.</summary>
public sealed record BlobMaintenanceStatus(bool IsMerging, long InMemoryRecordCount, int ReadOnlySegmentCount,
    long DiskSegmentRecordCount, IReadOnlyList<long> BottomSegmentRecordCounts);

internal enum MaintenanceAction : byte { Evict, Checkpoint, Merge, MergeRange, MergeAll, Compact, Wait, Cancel }

internal readonly record struct MaintenanceRequest(MaintenanceAction Action, int From = 0, int To = int.MaxValue)
{
  internal void Validate()
  {
    if (!Enum.IsDefined(Action))
      throw new ArgumentOutOfRangeException(nameof(Action));
    if (Action == MaintenanceAction.MergeRange)
    {
      ArgumentOutOfRangeException.ThrowIfNegative(From);
      ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(To, From);
    }
  }
}

/// <summary>Controls the one metadata tree shared by all containers. Remote calls require an administrator.</summary>
public sealed class BlobMaintenance
{
  readonly Func<CancellationToken, Task<BlobMaintenanceStatus>> status;
  readonly Func<MaintenanceRequest, CancellationToken, Task> execute;

  internal BlobMaintenance(Func<CancellationToken, Task<BlobMaintenanceStatus>> status,
      Func<MaintenanceRequest, CancellationToken, Task> execute)
  {
    this.status = status;
    this.execute = execute;
  }

  /// <summary>Returns segment counts and merge activity at the time of the request.</summary>
  public Task<BlobMaintenanceStatus> GetStatusAsync(CancellationToken cancellationToken = default) => status(cancellationToken);

  /// <summary>Rotates the mutable segment and starts merging frozen segments without waiting for completion.</summary>
  public Task EvictToDiskAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.Evict), cancellationToken);

  /// <summary>Rotates the mutable segment and waits for frozen memory segments to reach disk.</summary>
  public Task CheckpointAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.Checkpoint), cancellationToken);

  /// <summary>Starts merging frozen memory segments into the disk segment.</summary>
  public Task StartMergeAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.Merge), cancellationToken);

  /// <summary>Starts merging a range of bottom segments, newest first. An end past the oldest includes it.</summary>
  public Task StartBottomSegmentsMergeAsync(int fromIndex = 0, int toIndex = int.MaxValue, CancellationToken cancellationToken = default)
  {
    var request = new MaintenanceRequest(MaintenanceAction.MergeRange, fromIndex, toIndex);
    request.Validate();
    return execute(request, cancellationToken);
  }

  /// <summary>Merges the current bottom segments and waits for the merge to finish.</summary>
  public Task MergeAllBottomSegmentsAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.MergeAll), cancellationToken);

  /// <summary>Checkpoints metadata and merges the bottom segments. Blob volumes have a separate compaction policy.</summary>
  public Task CompactAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.Compact), cancellationToken);

  /// <summary>Waits for active merges and any follow-up merges. Cancelling the wait leaves the merges running.</summary>
  public Task WaitForBackgroundThreadsAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.Wait), cancellationToken);

  /// <summary>Asks ZoneTree to cancel active merges. Future merges can run normally.</summary>
  public Task TryCancelBackgroundThreadsAsync(CancellationToken cancellationToken = default) => execute(new(MaintenanceAction.Cancel), cancellationToken);
}
