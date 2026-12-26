namespace ZoneTree.BlobStorage.Server;

/// <summary>Protect the volumes a shared metadata snapshot can reference until its copy finishes.</summary>
internal sealed class BackupSource : IDisposable
{
  readonly BlobStoreCore core;
  readonly BlobContainerStore.Lease lifetime;
  readonly Guid lease = Guid.NewGuid();
  readonly HashSet<long> kept;
  readonly long next;
  internal long Id => core.Id;

  /// <summary>
  /// The volumes, with the length that has every byte the snapshot can point at, and the length their files may end
  /// before because no record points past it.
  /// </summary>
  internal List<(long Number, long Length, long Reached)> Files { get; } = [];

  internal BlobContainerStore Store { get; }

  /// <summary>The change count of the records from before the snapshot, which thus has every change it counts.</summary>
  internal long Changes { get; }

  internal long Blobs { get; private set; }

  internal BackupSource(BlobContainerStore store)
  {
    Store = store;
    core = store.Core;
    var volumes = core.Volumes.Snapshot();
    kept = volumes.Where(v => v.Record.State != BlobVolumeState.Retired).Select(v => v.Record.Number).ToHashSet();
    next = volumes.Length == 0 ? 1 : volumes[^1].Record.Number + 1;
    core.Leases.Take(lease, [], [.. kept], owned: true);
    lifetime = store.Acquire();
    Changes = core.Records.Changes;
  }

  // Include volumes created between taking the initial lease and freezing the snapshot.
  internal void Capture()
  {
    foreach (var (record, _) in core.Volumes.Snapshot())
    {
      if (record.Number < next && !kept.Contains(record.Number))
        continue;
      var reached = core.Volumes.ReachedOf(record.Number);
      var length = record.State == BlobVolumeState.Open || record.End <= 0 ? reached : record.End;
      if (length > BlobVolume.HeaderSize)
        Files.Add((record.Number, length, reached));
    }
    Blobs = Store.Statistics().Blobs;
    core.Leases.Take(lease, [], [.. Files.Select(v => v.Number)], owned: true);
  }

  public void Dispose()
  {
    core.Leases.Release(lease);
    lifetime.Dispose();
  }
}
