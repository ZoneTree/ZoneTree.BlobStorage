using ZoneTree.Composite;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobContainerStore
{
  internal readonly BlobStoreCore Core;

  internal BlobContainerStore(BlobDatabase blobs, ContainerRecord record, BlobRecords records)
  {
    Core = new BlobStoreCore(blobs, record, records);
    Versions = new BlobVersions(Core);
    Quotas = new BlobQuotas(Core);
    Writes = new BlobWrites(Core, Versions);
    Uploads = new BlobUploads(Core, Versions);
    Retention = new BlobRetention(Core, Writes, Versions, Uploads);
    Downloads = new BlobDownloads(Core, Versions);
    Stages = new BlobStages(Core, Writes);
    Appends = new BlobAppends(Core);
    Moves = new BlobMoves(Core, Versions);
    Copies = new BlobCopies(Core, Versions, Writes);
    Compaction = new BlobCompaction(Core);
  }

  internal long Id => Core.Id;

  internal string Name => Core.Name;

  internal bool IsDeleted => Core.IsDeleted;

  internal BlobContainerSettings Settings => Core.Settings;

  /// <summary>Whether a change failed and may have been stored, so the store takes no more until it opens again.</summary>
  internal bool HasUnfinishedChange => Core.HasUnfinishedChange;

  /// <summary>Puts, heads, deletes and lists of blobs by name.</summary>
  internal BlobWrites Writes { get; }

  /// <summary>The container's quota.</summary>
  internal BlobQuotas Quotas { get; }

  /// <summary>What the container deletes by itself.</summary>
  internal BlobRetention Retention { get; }

  /// <summary>The earlier versions of blobs, and the container's versioning.</summary>
  internal BlobVersions Versions { get; }

  /// <summary>Uploads in parts.</summary>
  internal BlobUploads Uploads { get; }

  /// <summary>The layouts downloads read, under their leases.</summary>
  internal BlobDownloads Downloads { get; }

  /// <summary>Staged blobs and their links.</summary>
  internal BlobStages Stages { get; }

  /// <summary>Append blobs and their appends.</summary>
  internal BlobAppends Appends { get; }

  /// <summary>Renames.</summary>
  internal BlobMoves Moves { get; }

  /// <summary>Server-side copies, and the sources they read.</summary>
  internal BlobCopies Copies { get; }

  /// <summary>The compaction of sealed volumes.</summary>
  internal BlobCompaction Compaction { get; }

  // The catalog owns one reference. After removal only existing operations can
  // keep this store alive, even if another container takes the same name.
  int references = 1;
  readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  internal Task Drained => drained.Task;

  internal readonly struct Lease(BlobContainerStore store) : IDisposable
  {
    public void Dispose() => store?.Release();
  }

  internal Lease? TryAcquire()
  {
    var count = Volatile.Read(ref references);
    while (count > 0 && !Core.IsDeleted)
    {
      var previous = Interlocked.CompareExchange(ref references, count + 1, count);
      if (previous == count)
        return new Lease(this);
      count = previous;
    }
    return null;
  }

  internal Lease Acquire() => TryAcquire() ?? throw new BlobContainerNotFoundException($"Container '{Name}' was deleted.");

  void Release()
  {
    if (Interlocked.Decrement(ref references) == 0)
      drained.SetResult();
  }

  /// <summary>Whether the store counted its records as it opened, rather than starting from saved totals.</summary>
  internal bool CountedRecords { get; private set; }

  /// <summary>
  /// Finishes the intents a store that stopped left, and reads the volumes, the uploads and the links of staged blobs.
  /// Starts from the totals a clean shutdown saved, or counts every record without them. Then it discards the uploads
  /// that ended with their connections. A damaged record keeps no store from opening: it is logged, and what it may own
  /// stays.
  /// </summary>
  /// <param name="saved">The saved totals; null for none that can be used.</param>
  internal async Task LoadAsync(BlobTotals saved)
  {
    // An intent changes records that the saved totals count as they were.
    if (Core.FinishIntents())
      saved = null;
    var ephemeral = new List<Guid>();
    Read(BlobKeys.EveryVolume, (key, value) =>
    {
      if (Core.TryDecode(key, value, static (key, value) => BlobVolumeRecord.Decode(BlobKeys.ParseVolume(key), value)) is { } volume)
        Core.Volumes.Load(volume);
      else
        Core.Volumes.Rebuild(BlobKeys.ParseVolume(key), Core.Options.VolumeSize);
    });
    Read(BlobKeys.EveryStage, (key, value) =>
    {
      if (Core.TryDecode(key, value, BlobRecord.Decode) is { } stage)
        Stages.Track(key, stage);
      else
        Stages.TrackDamaged(key);
    });
    Read(BlobKeys.EveryUpload, (key, value) =>
    {
      if (Core.TryDecode(key, value, BlobUploadRecord.Decode)?.Ephemeral == true)
        ephemeral.Add(BlobKeys.ParseUpload(key));
    });
    var totals = saved;
    if (totals == null || !totals.Volumes.All(use => Core.Volumes.CanHold(use.Number)))
    {
      CountedRecords = true;
      totals = BlobTotals.Count(Core.Records);
      foreach (var use in totals.Volumes)
      {
        if (Core.Volumes.CanHold(use.Number))
          continue;
        Core.Blobs.Logger.LogError($"Blobs of container '{Name}' use volume {use.Number}, which has no usable record. It is rebuilt from its file.");
        Core.Volumes.Rebuild(use.Number, Core.Options.VolumeSize);
      }
    }
    Core.Volumes.LoadUse(totals.Volumes);
    Core.Counts.Load(totals);
    Core.Damage.Load(totals.Damaged);
    foreach (var writeId in totals.Orphans)
      Core.QueueOrphan(writeId);
    foreach (var writeId in ephemeral)
      await Uploads.DiscardEndedAsync(writeId).ConfigureAwait(false);
  }

  void Read(CompositeKeyRange range, Action<byte[], byte[]> load)
  {
    using var iterator = Core.Records.CreateIterator();
    iterator.Seek(range.Lower);
    while (iterator.Next() && range.Contains(iterator.CurrentKey))
      load(iterator.CurrentKey.ToArray(), iterator.CurrentValue);
  }

  /// <summary>
  /// Ends the store as the server shuts down, and returns what its records add up to; null if an operation still holds
  /// it, or if a change is unfinished. The next start counts them then.
  /// </summary>
  internal BlobTotals Close()
  {
    // Without the catalog's reference no operation can start, so nothing changes the records after this.
    if (Interlocked.CompareExchange(ref references, 0, 1) != 1 || Core.HasUnfinishedChange)
      return null;
    return Core.Counts.Save(Core.Volumes.Uses(), [.. Core.Orphans], Core.Damage.Uncounted);
  }

  internal BlobContainerStatistics Statistics() => Core.Counts.Statistics(Name, Core.Volumes.StoredBytes());

  /// <summary>Ends the store of a deleted container: its requests fail.</summary>
  internal void Delete()
  {
    Core.Delete();
    Release();
  }
}
