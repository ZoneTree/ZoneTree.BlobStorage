using System.Collections.Concurrent;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// What the parts of a container's store share: its records column, the locks of its blobs' stripes, its volumes,
/// the downloads' leases, its counts, and the one way its records change, a <see cref="BlobChanges"/> applied whole.
/// A change of several keys writes an intent first, the commit point, then each key, then deletes the intent; a store
/// that opens finishes every intent it finds before it reads anything, so a change that stopped part way completes,
/// and the counts never hold half of one. A store whose change failed after its intent takes no more changes, and the
/// next startup opens the store again, which finishes the change. What a change counts, the bytes its records use in their volumes, and the parts its versions leave behind,
/// the core works out from the records the keys held before and hold after.
/// </summary>
internal sealed class BlobStoreCore : IDisposable
{
  const int StripeCount = 256;

  // The locks of the blobs' stripes, which a write holds through its check and its records' change.
  readonly AsyncGate[] Stripes = new AsyncGate[StripeCount];
  // The versions whose parts no record holds any more, which go once no download reads them.
  readonly ConcurrentDictionary<Guid, byte> OrphanWrites = new();
  long lastIntent;
  volatile bool deleted;
  volatile bool closed;
  volatile bool unfinished;

  internal BlobStoreCore(BlobDatabase blobs, ContainerRecord record, BlobRecords records)
  {
    Blobs = blobs;
    Options = blobs.Options;
    Id = record.Id;
    Name = record.Name;
    Records = records;
    Volumes = new BlobVolumeRegistry(records, record.Name);
    Writer = new BlobVolumeWriter(blobs, Id, Volumes);
    Leases = new BlobDownloadLeases(Options.DownloadLease);
    for (var index = 0; index < StripeCount; ++index)
      Stripes[index] = new AsyncGate();
  }

  internal BlobDatabase Blobs { get; }

  internal BlobStorageOptions Options { get; }

  internal BlobVolumeWriter Writer { get; }

  internal long Id { get; }

  internal string Name { get; }

  /// <summary>The records column, which the parts read; they change it only through <see cref="ApplyAsync"/>, and the volumes' registry its volumes' records.</summary>
  internal BlobRecords Records { get; }

  internal BlobVolumeRegistry Volumes { get; }

  internal BlobDownloadLeases Leases { get; }

  internal BlobCounts Counts { get; } = new();

  /// <summary>When the store opened, as <see cref="Environment.TickCount64"/> counts.</summary>
  internal long OpenedTicks { get; } = Environment.TickCount64;

  /// <summary>Runs after each blob's record a change wrote or deleted, with its key and its new record, null for none.</summary>
  internal Action<byte[], BlobRecord> BlobChanged { get; set; }

  internal bool IsDeleted => deleted;

  internal bool IsClosed => closed;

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

  // Compaction and the upkeep of the volumes take turns, and end with the store.
  readonly SemaphoreSlim Maintaining = new(1, 1);

  /// <summary>Closes the store: its upkeep ends after the round that runs.</summary>
  public void Dispose()
  {
    closed = true;
    if (Maintaining.Wait(0))
      Maintaining.Dispose();
  }

  /// <summary>Takes the store's turn for a round of compaction or upkeep; false once the store closed.</summary>
  internal async Task<bool> EnterRoundAsync(CancellationToken cancellationToken)
  {
    if (closed)
      return false;
    await Maintaining.WaitAsync(cancellationToken).ConfigureAwait(false);
    if (!closed)
      return true;
    Maintaining.Dispose();
    return false;
  }

  /// <summary>Ends a round; the round that ends after the store closed lets its lock go with it.</summary>
  internal void ExitRound()
  {
    if (closed)
      Maintaining.Dispose();
    else
      Maintaining.Release();
  }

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

  static int StripeIndexOf(string text) => (int)((uint)StringComparer.Ordinal.GetHashCode(text) % StripeCount);

  /// <summary>Takes the lock of a text's stripe: a blob's name, a staged blob's key, or an upload's id.</summary>
  internal ValueTask<AsyncGate.Held> LockAsync(string text) => Stripes[StripeIndexOf(text)].EnterAsync();

  /// <summary>Takes the lock of the stripe of the blob under a key, which its earlier versions share.</summary>
  internal ValueTask<AsyncGate.Held> LockKeyAsync(byte[] key) => LockAsync(BlobKeys.LockOf(key));

  /// <summary>Takes the locks of two texts' stripes, in the order of the stripes, or the one lock they share.</summary>
  internal async ValueTask<Locks> LockAsync(string first, string second)
  {
    var (low, high) = (StripeIndexOf(first), StripeIndexOf(second));
    if (low == high)
      return new Locks(await Stripes[low].EnterAsync().ConfigureAwait(false), default);
    if (low > high)
      (low, high) = (high, low);
    var held = await Stripes[low].EnterAsync().ConfigureAwait(false);
    try
    {
      return new Locks(held, await Stripes[high].EnterAsync().ConfigureAwait(false));
    }
    catch
    {
      held.Dispose();
      throw;
    }
  }

  /// <summary>Two stripes' locks, held until disposed.</summary>
  internal readonly struct Locks(AsyncGate.Held first, AsyncGate.Held second) : IDisposable
  {
    public void Dispose()
    {
      second.Dispose();
      first.Dispose();
    }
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
    using var iterator = Records.Storage.CreateIterator(IteratorType.NoRefresh, includeDeletedRecords: false, contributeToTheBlockCache: false);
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

  // The changes of the container's settings take turns, so each builds on the one before.
  readonly AsyncGate SettingsGate = new();

  internal async Task ChangeSettingsAsync(Func<BlobContainerSettings, BlobContainerSettings> change, CancellationToken cancellationToken)
  {
    ThrowUnlessWritable();
    using (await SettingsGate.EnterAsync(cancellationToken).ConfigureAwait(false))
    {
      ThrowIfDeleted();
      Blobs.Update(Id, item => item with { Settings = change(item.Settings) });
    }
  }

  /// <summary>
  /// Applies a change of the records, under the locks of the blobs it changes, and counts it: a change of one key
  /// writes it, one of several writes an intent first. A change that adds to what the container's quota bounds is
  /// admitted first, so it changes nothing if the quota refuses it. The extents of the new records count in before
  /// anything is written, those of the old ones out once the change applied, and the parts of a version no record
  /// holds any more go once no download reads them. The caller makes the change durable.
  /// </summary>
  /// <exception cref="BlobQuotaExceededException">The change would take the container past a bound of its quota.</exception>
  /// <exception cref="InvalidOperationException">A volume the new records' extents are in was retired, or the store has an unfinished change.</exception>
  internal async Task ApplyAsync(BlobChanges changes)
  {
    var items = changes.Items;
    if (items.Count == 0)
      return;
    if (unfinished)
      throw new InvalidOperationException($"Restart the server to recover an unfinished change in container '{Name}'.");
    var olds = items.Select(item => ReadOld(item.Key)).ToArray();
    var usage = UsageOf(items, olds);
    using var admission = Counts.Admit(usage.Change, Settings.Quota, Name);
    var counted = new List<BlobExtentLocation[]>(items.Count);
    try
    {
      foreach (var item in items)
      {
        if (item.Extents is { } extents)
        {
          Volumes.Account(extents, 1, requireUsable: true);
          counted.Add(extents);
        }
      }
    }
    catch
    {
      Uncount(counted);
      throw;
    }
    var encoded = items.Select(item => (item.Key, item.Encoded)).ToArray();
    var committed = false;
    try
    {
      if (items.Count == 1)
      {
        await WriteAsync(encoded[0].Key, encoded[0].Encoded).ConfigureAwait(false);
        committed = true;
      }
      else
      {
        var intent = BlobKeys.OfIntent(Interlocked.Increment(ref lastIntent));
        await Records.UpsertValueAsync(intent, BlobChanges.EncodeIntent(encoded)).ConfigureAwait(false);
        // The intent holds the whole change from here on: a store that opens on it finishes it.
        committed = true;
        foreach (var (key, value) in encoded)
          await WriteAsync(key, value).ConfigureAwait(false);
        await Records.DeleteKeyAsync(intent).ConfigureAwait(false);
      }
    }
    catch
    {
      if (committed)
      {
        // The intent holds the change: the store that opens next finishes it, and this one takes no other.
        unfinished = true;
        Count(items, olds, usage, admission);
      }
      else
        Uncount(counted);
      throw;
    }
    Count(items, olds, usage, admission);
  }

  /// <summary>
  /// Checks, before a write stores its bytes, that the container's quota has room for the change the write plans to
  /// apply, as the records and the counts hold them now, so a write whose plan does not fit stores none. The change's
  /// admission as it applies decides: writes that run at once may fill the room meanwhile.
  /// </summary>
  /// <param name="plan">Makes the change the write plans, which it judges as <see cref="ApplyAsync"/> would; null for none. It runs only for a container with a quota.</param>
  /// <exception cref="BlobQuotaExceededException">The change would take the container past a bound of its quota.</exception>
  internal void ThrowUnlessRoomFor(Func<BlobChanges> plan)
  {
    if (Settings.Quota is not { } quota || plan() is not { } changes)
      return;
    var items = changes.Items;
    Counts.ThrowUnlessRoom(UsageOf(items, items.Select(item => ReadOld(item.Key)).ToArray()).Change, quota, Name);
  }

  ValueTask WriteAsync(byte[] key, byte[] value) => value == null ? Records.DeleteKeyAsync(key) : Records.UpsertValueAsync(key, value);

  void Uncount(IEnumerable<BlobExtentLocation[]> counted)
  {
    foreach (var extents in counted)
      Volumes.Account(extents, -1, requireUsable: false);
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
  void Count(IReadOnlyList<BlobChanges.Change> items, object[] olds, ChangeUsage usage, BlobCounts.Admission admission)
  {
    // What the quota bounds counts at once, with the admission's share going.
    Counts.Settle(admission, () =>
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
    });
    var holding = items.Select(item => item.Value).OfType<BlobRecord>().Where(record => record.HasPartRecords)
        .Select(record => record.WriteId).ToHashSet();
    for (var index = 0; index < items.Count; ++index)
    {
      var item = items[index];
      switch (olds[index])
      {
        case BlobRecord old:
          if (old.Extents != null)
            Volumes.Account(old.Extents, -1, requireUsable: false);
          // A version a change moved, as to an earlier version's key or another name, keeps its parts.
          if (old.HasPartRecords && !holding.Contains(old.WriteId))
            QueueOrphan(old.WriteId);
          break;
        case BlobPartRecord part:
          Volumes.Account(part.Extents, -1, requireUsable: false);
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
    using (var iterator = Records.Storage.CreateIterator(IteratorType.NoRefresh, includeDeletedRecords: false, contributeToTheBlockCache: false))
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
        WaitFor(bytes == null ? Records.DeleteKeyAsync(changed) : Records.UpsertValueAsync(changed, bytes));
      WaitFor(Records.DeleteKeyAsync(key));
    }
  }

  static void WaitFor(ValueTask write)
  {
    if (write.IsCompleted)
      write.GetAwaiter().GetResult();
    else
      write.AsTask().GetAwaiter().GetResult();
  }
}
