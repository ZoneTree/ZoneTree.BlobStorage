using System.Collections.Concurrent;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Coordinates a container's records, locks, volumes, download leases and usage counts.
/// For a multi-key change, the core writes a recovery intent, applies the records and
/// then removes the intent. If a change fails after the intent is written, the container
/// stops accepting writes. Startup replays pending intents before rebuilding counts.
/// </summary>
internal sealed class BlobStoreCore
{
  // The versions whose parts no record holds any more, which go once no download reads them.
  readonly ConcurrentDictionary<Guid, byte> OrphanWrites = new();
  long lastIntent;
  volatile bool deleted;
  volatile bool unfinished;

  internal BlobStoreCore(BlobDatabase blobs, ContainerRecord record, BlobRecords records)
  {
    Blobs = blobs;
    Options = blobs.Options;
    Id = record.Id;
    Name = record.Name;
    Records = records;
    Counts = new BlobCounts(this);
    Volumes = new BlobVolumeRegistry(records, record.Name);
    Writer = new BlobVolumeWriter(blobs, Id, Volumes);
    Leases = new BlobDownloadLeases(Options.DownloadLease, Volumes);
  }

  internal BlobDatabase Blobs { get; }

  internal BlobStorageOptions Options { get; }

  internal BlobVolumeWriter Writer { get; }

  internal long Id { get; }

  internal string Name { get; }

  /// <summary>The container's view of the shared tree. Blob changes go through <see cref="Apply"/>. The volume registry manages volume records.</summary>
  internal BlobRecords Records { get; }

  internal BlobVolumeRegistry Volumes { get; }

  internal BlobDownloadLeases Leases { get; }

  internal BlobCounts Counts { get; }

  /// <summary>When the store opened, as <see cref="Environment.TickCount64"/> counts.</summary>
  internal long OpenedTicks { get; } = Environment.TickCount64;

  /// <summary>Runs after each blob's record a change wrote or deleted, with its key and its new record, null for none.</summary>
  internal Action<byte[], BlobRecord> BlobChanged { get; set; }

  internal bool IsDeleted => deleted;

  /// <summary>
  /// Whether a change failed after its intent was written: the records hold part of it until a store that opens
  /// finishes it, so this one takes no more changes, which the intent's replay would write over.
  /// </summary>
  internal bool HasUnfinishedChange => unfinished;

  /// <summary>The versions whose parts no record holds any more.</summary>
  internal ICollection<Guid> Orphans => OrphanWrites.Keys;

  internal void QueueOrphan(Guid writeId) => OrphanWrites[writeId] = 0;

  internal void ForgetOrphan(Guid writeId) => OrphanWrites.TryRemove(writeId, out _);

  internal void Delete() => deleted = true;

  internal void ThrowIfDeleted()
  {
    if (deleted)
      throw new BlobContainerNotFoundException($"Container '{Name}' was deleted.");
  }

  /// <summary>Checks that the container takes writes of a blob with a name.</summary>
  internal void ThrowUnlessWritable(string name)
  {
    ThrowIfDeleted();
    BlobNames.ValidateBlob(name);
  }

  /// <summary>Checks that the container takes writes.</summary>
  internal void ThrowUnlessWritable()
  {
    ThrowIfDeleted();
  }

  /// <summary>Reads the record of the blob under a key; null if none is there.</summary>
  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal BlobRecord Find(byte[] key) => Records.TryGet(key, out var value) ? BlobRecord.Decode(key, value) : null;

  /// <summary>
  /// Reads the record a write replaces; null if no blob is under the key, or for a record that cannot be read, which
  /// the write replaces as well and the counts never held.
  /// </summary>
  internal BlobRecord FindReplaced(byte[] key, out bool exists)
  {
    exists = Records.TryGet(key, out var value);
    if (!exists)
      return null;
    try
    {
      return BlobRecord.Decode(key, value);
    }
    catch (BlobCorruptionException error)
    {
      Blobs.Logger.LogError($"The record that a write replaces in container '{Name}' is corrupt. The write replaces it.", error);
      return null;
    }
  }

  /// <summary>The parts of a version, in the order of their numbers.</summary>
  internal SortedDictionary<int, BlobPartRecord> ReadParts(Guid writeId)
  {
    var parts = new SortedDictionary<int, BlobPartRecord>();
    var range = BlobKeys.PartsOf(writeId);
    using var iterator = Records.CreateIterator();
    iterator.Seek(range.Lower);
    while (iterator.Next() && range.Contains(iterator.CurrentKey))
      parts[BlobKeys.ParsePart(iterator.CurrentKey).Number] = BlobPartRecord.Decode(iterator.CurrentKey, iterator.CurrentValue);
    return parts;
  }

  /// <summary>Checks a request's conditions against the blob under a key as it is.</summary>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  internal static void Check(BlobConditions conditions, BlobRecord existing, byte[] key)
  {
    if (conditions == null)
      return;
    var blob = BlobKeys.Describe(key);
    if (conditions.IfMatch != null && (existing == null ||
        conditions.IfMatch != BlobConditions.AnyVersion && conditions.IfMatch != existing.VersionTag))
      throw new BlobConditionFailedException(existing == null
          ? $"The {blob} does not exist."
          : $"The {blob} has the version tag '{existing.VersionTag}', not '{conditions.IfMatch}'.");
    if (conditions.IfNoneMatch != null && existing != null &&
        (conditions.IfNoneMatch == BlobConditions.AnyVersion || conditions.IfNoneMatch == existing.VersionTag))
      throw new BlobConditionFailedException(conditions.IfNoneMatch == BlobConditions.AnyVersion
          ? $"The {blob} exists."
          : $"The {blob} has the version tag '{existing.VersionTag}'.");
  }

  internal BlobNotFoundException NotFound(byte[] key) => new($"The {BlobKeys.Describe(key)} does not exist in container '{Name}'.");

  internal BlobContainerSettings Settings => Blobs.Get(Id).Settings;

  internal Task ChangeSettingsAsync(Func<BlobContainerSettings, BlobContainerSettings> change, CancellationToken cancellationToken)
      => Blobs.UpdateAsync(Id, item => item with { Settings = change(item.Settings) }, cancellationToken);

  /// <summary>
  /// Applies a change of the records, under the locks of the blobs it changes, and counts it: a change of one key
  /// writes it, one of several writes an intent first. A change that adds to what the container's quota bounds is
  /// admitted first, so it changes nothing if the quota refuses it. The extents of the new records count in before
  /// anything is written, those of the old ones out once the change applied, and the parts of a version no record
  /// holds any more go once no download reads them. The caller applies the WAL sync policy.
  /// </summary>
  /// <exception cref="BlobQuotaExceededException">The change would take the container past a bound of its quota.</exception>
  /// <exception cref="InvalidOperationException">A volume the new records' extents are in was retired, or the store has an unfinished change.</exception>
  internal void Apply(BlobChanges changes)
  {
    var items = changes.Items;
    if (items.Count == 0)
      return;
    if (unfinished)
      throw new InvalidOperationException($"Restart the server to recover an unfinished change in container '{Name}'.");
    var olds = items.Select(item => ReadOld(item.Key)).ToArray();
    var usage = UsageOf(items, olds);
    var counted = 0;
    var committed = false;
    Counts.Reserve(usage.Change);
    try
    {
      for (; counted < items.Count; ++counted)
        if (items[counted].Extents is { } extents)
          Volumes.Account(extents);
      if (items.Count == 1)
      {
        Write(items[0].Key, items[0].Encoded);
        committed = true;
      }
      else
      {
        var encoded = items.Select(item => (item.Key, item.Encoded)).ToArray();
        var intent = BlobKeys.OfIntent(Interlocked.Increment(ref lastIntent));
        Records.Upsert(intent, BlobChanges.EncodeIntent(encoded));
        // The intent holds the whole change from here on: a store that opens on it finishes it.
        committed = true;
        foreach (var (key, value) in encoded)
          Write(key, value);
        Records.Delete(intent);
      }
    }
    catch
    {
      if (committed)
      {
        // The intent holds the change: the store that opens next finishes it, and this one takes no other.
        unfinished = true;
        Count(items, olds, usage);
      }
      else
      {
        for (var i = 0; i < counted; ++i)
          if (items[i].Extents is { } extents)
            Volumes.Unaccount(extents);
      }
      throw;
    }
    finally { Counts.Settle(usage.Change, committed); }
    Count(items, olds, usage);
  }

  /// <summary>
  /// Checks, before a write stores its bytes, that the container's quota has room for the change the write plans to
  /// apply, as the records and the counts hold them now, so a write whose plan does not fit stores none. The change's
  /// admission as it applies decides: writes that run at once may fill the room meanwhile.
  /// </summary>
  /// <param name="plan">Makes the change the write plans, which it judges as <see cref="Apply"/> would; null for none. It runs only for a container with a quota.</param>
  /// <exception cref="BlobQuotaExceededException">The change would take the container past a bound of its quota.</exception>
  internal void ThrowUnlessRoomFor(Func<BlobChanges> plan)
  {
    if (Settings.Quota is not { } quota || plan() is not { } changes)
      return;
    var items = changes.Items;
    Counts.ThrowUnlessRoom(UsageOf(items, items.Select(item => ReadOld(item.Key)).ToArray()).Change, quota);
  }

  void Write(byte[] key, byte[] value)
  {
    if (value == null)
      Records.Delete(key);
    else
      Records.Upsert(key, value);
  }

  /// <summary>
  /// What a key holds before a change, as the counts hold it: a blob's or a part's record; null for none, for a key
  /// that counts nothing, and for a record that cannot be read, which the counts never held.
  /// </summary>
  object ReadOld(byte[] key)
  {
    if (!Records.TryGet(key, out var value))
      return null;
    try
    {
      return BlobKeys.KindOf(key) switch
      {
        BlobKeys.Blob or BlobKeys.Version or BlobKeys.Stage => BlobRecord.Decode(key, value),
        BlobKeys.Part => BlobPartRecord.Decode(key, value),
        _ => null
      };
    }
    catch (BlobCorruptionException error)
    {
      Blobs.Logger.LogError($"The record that a change replaces in container '{Name}' is corrupt. The change replaces it.", error);
      return null;
    }
  }

  /// <summary>What a change adds to what the quota bounds, with what it changes of the parts of uploads that have not ended.</summary>
  /// <param name="Change">What it adds to the bytes and blobs the quota bounds.</param>
  /// <param name="Pending">What it adds to the bytes of each upload's parts; null for nothing.</param>
  /// <param name="Ended">The uploads it ends, whose parts become a blob's or go; null for none.</param>
  readonly record struct ChangeUsage(BlobUsage Change, List<(Guid WriteId, long Bytes)> Pending, HashSet<Guid> Ended);

  /// <summary>
  /// What a change adds to what the container's quota bounds, from what its keys hold before and after: the bytes and
  /// blobs of its blobs and staged blobs, the bytes of their earlier versions, and the bytes of the parts of uploads
  /// that have not ended, which an upload's end takes out, as its parts become its blob's or go.
  /// </summary>
  ChangeUsage UsageOf(IReadOnlyList<BlobChanges.Change> items, object[] olds)
  {
    HashSet<Guid> beginning = null;
    HashSet<Guid> ending = null;
    foreach (var item in items.Where(item => BlobKeys.KindOf(item.Key) == BlobKeys.Upload))
    {
      if (item.Value == null)
        (ending ??= []).Add(BlobKeys.ParseUpload(item.Key));
      else
        (beginning ??= []).Add(BlobKeys.ParseUpload(item.Key));
    }
    var usage = new BlobUsage(0, 0);
    List<(Guid, long)> pending = null;
    for (var index = 0; index < items.Count; ++index)
    {
      var key = items[index].Key;
      switch (BlobKeys.KindOf(key))
      {
        case BlobKeys.Blob:
        case BlobKeys.Stage:
          {
            var (old, now) = (olds[index] as BlobRecord, items[index].Value as BlobRecord);
            usage = usage.Add((now?.Size ?? 0) - (old?.Size ?? 0), (now == null ? 0 : 1) - (old == null ? 0 : 1));
            break;
          }
        case BlobKeys.Version:
          usage = usage.Add(((items[index].Value as BlobRecord)?.Size ?? 0) - ((olds[index] as BlobRecord)?.Size ?? 0), 0);
          break;
        case BlobKeys.Part:
          {
            // A part counts while its upload has not ended; an append's or a copy's parts are their blob's.
            var writeId = BlobKeys.ParsePart(key).WriteId;
            if (ending?.Contains(writeId) == true || beginning?.Contains(writeId) != true && !Records.TryGet(BlobKeys.OfUpload(writeId), out _))
              break;
            var added = ((items[index].Value as BlobPartRecord)?.Size ?? 0) - ((olds[index] as BlobPartRecord)?.Size ?? 0);
            usage = usage.Add(added, 0);
            (pending ??= []).Add((writeId, added));
            break;
          }
        case BlobKeys.Upload when items[index].Value == null:
          usage = usage.Add(-Counts.PendingOf(BlobKeys.ParseUpload(key)), 0);
          break;
      }
    }
    return new ChangeUsage(usage, pending, ending);
  }

  /// <summary>
  /// Counts an applied change: the old records out, the new ones in, the parts no record holds any more out, and the
  /// parts of uploads that have not ended as the change changes them.
  /// </summary>
  void Count(IReadOnlyList<BlobChanges.Change> items, object[] olds, ChangeUsage usage)
  {
    foreach (var (writeId, bytes) in usage.Pending ?? [])
      Counts.AddPending(writeId, bytes);
    foreach (var writeId in usage.Ended ?? [])
      Counts.EndPending(writeId);
    for (var index = 0; index < items.Count; ++index)
    {
      if (olds[index] is BlobRecord old)
        Counts.Remove(items[index].Key, old);
      if (items[index].Value is BlobRecord record)
        Counts.Add(items[index].Key, record);
    }
    var holding = items.Select(item => item.Value).OfType<BlobRecord>().Where(record => record.HasPartRecords)
        .Select(record => record.WriteId).ToHashSet();
    for (var index = 0; index < items.Count; ++index)
    {
      var item = items[index];
      switch (olds[index])
      {
        case BlobRecord old:
          if (old.Extents != null)
            Volumes.Unaccount(old.Extents);
          // A version a change moved, as to an earlier version's key or another name, keeps its parts.
          if (old.HasPartRecords && !holding.Contains(old.WriteId))
            QueueOrphan(old.WriteId);
          break;
        case BlobPartRecord part:
          Volumes.Unaccount(part.Extents);
          break;
      }
      if (BlobKeys.KindOf(item.Key) is BlobKeys.Blob or BlobKeys.Stage or BlobKeys.Version)
        BlobChanged?.Invoke(item.Key, item.Value as BlobRecord);
    }
  }

  /// <summary>
  /// Finishes the intents a store that stopped left, in the order they were written, as the store opens and before it
  /// reads any other record: each key is written as its intent says, which a change that applied in part writes again
  /// to the same values, then the intent goes.
  /// </summary>
  internal void FinishIntents()
  {
    var intents = new List<(byte[] Key, byte[] Value)>();
    using (var iterator = Records.CreateIterator())
    {
      iterator.Seek(BlobKeys.EveryIntent.Lower);
      while (iterator.Next() && BlobKeys.EveryIntent.Contains(iterator.CurrentKey))
        intents.Add((iterator.CurrentKey, iterator.CurrentValue));
    }
    foreach (var (key, value) in intents)
    {
      lastIntent = Math.Max(lastIntent, BlobKeys.ParseIntent(key));
      (byte[] Key, byte[] Value)[] changes;
      try
      {
        changes = BlobChanges.DecodeIntent(value);
      }
      catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
      {
        // An intent that cannot be read changes nothing; it stays for whoever looks into it.
        Blobs.Logger.LogError($"The {BlobKeys.Describe(key)} of container '{Name}' is malformed. It changes nothing and stays.", error);
        continue;
      }
      foreach (var (changed, bytes) in changes)
        Write(changed, bytes);
      Records.Delete(key);
    }
  }
}
