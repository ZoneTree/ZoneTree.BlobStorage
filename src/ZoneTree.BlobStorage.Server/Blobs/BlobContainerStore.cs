using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobContainerStore : IDisposable
{
  internal readonly BlobStoreCore Core;

  internal BlobContainerStore(BlobDatabase blobs, ContainerRecord record, BlobRecords records)
  {
    Core = new BlobStoreCore(blobs, record, records);
    Versions = new BlobVersions(Core);
    Quotas = new BlobQuotas(Core);
    Writes = new BlobWrites(Core, Versions);
    Uploads = new BlobUploads(Core, Versions);
    Downloads = new BlobDownloads(Core, Versions);
    Stages = new BlobStages(Core, Writes);
    Appends = new BlobAppends(Core);
    Moves = new BlobMoves(Core, Versions);
    Copies = new BlobCopies(Core, Versions, Downloads, Writes);
    Compaction = new BlobCompaction(Core);
  }

  internal long Id => Core.Id;

  internal string Name => Core.Name;

  internal bool IsDeleted => Core.IsDeleted;

  internal BlobContainerSettings Settings => Core.Settings;

  /// <summary>Whether a change failed after its intent, so the store opens again, which finishes it.</summary>
  internal bool HasUnfinishedChange => Core.HasUnfinishedChange;

  /// <summary>Puts, heads, deletes and lists of blobs by name.</summary>
  internal BlobWrites Writes { get; }

  /// <summary>The container's quota.</summary>
  internal BlobQuotas Quotas { get; }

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

  /// <summary>
  /// Finishes the intents a store that stopped left, then scans the records: counts the blobs, their earlier versions
  /// and their bytes, the bytes of the parts of uploads that have not ended, the bytes each volume's blobs and parts
  /// use, reads the volumes, the uploads and the links of
  /// staged blobs, and finds the parts no upload or blob keeps, and the uploads that ended with their connections,
  /// which it discards.
  /// </summary>
  internal async Task LoadAsync()
  {
    Core.FinishIntents();
    var multipart = new HashSet<Guid>();
    var withParts = new HashSet<Guid>();
    var pending = new HashSet<Guid>();
    // The bytes of the parts under each write, which count toward the quota for an upload that has not ended.
    var partBytes = new Dictionary<Guid, long>();
    var ephemeral = new List<Guid>();
    using (var iterator = Core.Records.CreateIterator())
    {
      while (iterator.Next())
      {
        var key = iterator.CurrentKey;
        try
        {
          switch (BlobKeys.KindOf(key))
          {
            case BlobKeys.Blob:
            case BlobKeys.Version:
            case BlobKeys.Stage:
              {
                var record = BlobRecord.Decode(key, iterator.CurrentValue);
                Core.Counts.Add(key, record);
                if (record.HasPartRecords)
                  multipart.Add(record.WriteId);
                else if (record.Extents != null)
                  Core.Volumes.LoadUse(record.Extents);
                Stages.Track(key, record);
                break;
              }
            case BlobKeys.Part:
              {
                var part = BlobPartRecord.Decode(key, iterator.CurrentValue);
                Core.Volumes.LoadUse(part.Extents);
                var writeId = BlobKeys.ParsePart(key).WriteId;
                withParts.Add(writeId);
                partBytes[writeId] = partBytes.GetValueOrDefault(writeId) + part.Size;
                break;
              }
            case BlobKeys.Upload:
              {
                var writeId = BlobKeys.ParseUpload(key);
                pending.Add(writeId);
                if (BlobUploadRecord.Decode(key, iterator.CurrentValue).Ephemeral)
                  ephemeral.Add(writeId);
                break;
              }
            case BlobKeys.Volume:
              Core.Volumes.Load(BlobVolumeRecord.Decode(BlobKeys.ParseVolume(key), iterator.CurrentValue));
              break;
          }
        }
        catch (BlobCorruptionException error)
        {
          // Skipping a record would let compaction reclaim extents it still owns.
          throw new InvalidDataException($"Cannot load a damaged record of container '{Name}'.", error);
        }
      }
    }
    foreach (var number in Core.Volumes.EndLoad())
      throw new BlobCorruptionException($"Missing metadata for volume {number} in container '{Name}'.");
    // The parts of the uploads that have not ended count toward the quota until they do.
    foreach (var writeId in pending)
      Core.Counts.AddPending(writeId, partBytes.GetValueOrDefault(writeId));
    // Parts that no upload and no blob keeps go, as do the uploads that ended with the connections that began them.
    foreach (var writeId in withParts)
    {
      if (!multipart.Contains(writeId) && !pending.Contains(writeId))
        Core.QueueOrphan(writeId);
    }
    foreach (var writeId in ephemeral)
      await Uploads.DiscardEndedAsync(writeId).ConfigureAwait(false);
  }

  internal BlobContainerStatistics Statistics() => Core.Counts.Statistics(Name, Core.Volumes.StoredBytes());

  /// <summary>Ends the store of a deleted container: its requests fail.</summary>
  internal void Delete()
  {
    Core.Delete();
    Release();
  }

  /// <summary>Stops container maintenance after the current round. The database owns the shared tree.</summary>
  public void Dispose()
  {
    Core.Dispose();
  }
}
