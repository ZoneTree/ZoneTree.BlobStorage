namespace ZoneTree.BlobStorage.Server;

/// <summary>Protect the volumes a shared metadata snapshot can reference until its copy finishes.</summary>
internal sealed class BlobBackups : IDisposable
{
  readonly BlobStoreCore core;
  readonly BlobContainerStore.Lease lifetime;
  readonly Guid lease = Guid.NewGuid();
  readonly HashSet<long> kept;
  readonly long next;
  internal long Id => core.Id;
  internal List<(long Number, long Length)> Files { get; } = [];

  internal BlobBackups(BlobContainerStore store)
  {
    core = store.Core;
    var volumes = core.Volumes.Snapshot();
    kept = volumes.Where(v => v.Record.State != BlobVolumeState.Retired).Select(v => v.Record.Number).ToHashSet();
    next = volumes.Length == 0 ? 1 : volumes[^1].Record.Number + 1;
    core.Leases.Take(lease, [], [.. kept], owned: true);
    lifetime = store.Acquire();
  }

  // Include volumes created between taking the initial lease and freezing the snapshot.
  internal void Capture()
  {
    foreach (var (record, _) in core.Volumes.Snapshot())
    {
      if (record.Number < next && !kept.Contains(record.Number))
        continue;
      var length = record.State == BlobVolumeState.Open || record.End <= 0 ? core.Volumes.ReachedOf(record.Number) : record.End;
      if (length > BlobVolume.HeaderSize)
        Files.Add((record.Number, length));
    }
    core.Leases.Take(lease, [], [.. Files.Select(v => v.Number)], owned: true);
  }

  public void Dispose()
  {
    core.Leases.Release(lease);
    lifetime.Dispose();
  }
}
