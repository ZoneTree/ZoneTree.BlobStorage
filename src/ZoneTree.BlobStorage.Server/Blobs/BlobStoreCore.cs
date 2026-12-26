using System.Collections.Concurrent;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Coordinates a container's records, locks, volumes, download leases and usage counts.
/// For a multi-key change, the core writes a recovery intent, applies the records and
/// then removes the intent. If a change fails and may have been stored, the container
/// stops accepting writes and reclaims nothing, since a restart can find what the records
/// held before the change or after it. Startup replays pending intents before rebuilding counts.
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
    Damage = new BlobDamage(record.Name, blobs.Logger);
    Volumes = new BlobVolumeRegistry(records, record.Name);
    Writer = new BlobVolumeWriter(blobs, Id, Volumes, ThrowIfUnfinished);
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

  /// <summary>The records that cannot be read, and what the container may not reclaim because of them.</summary>
  internal BlobDamage Damage { get; }

  /// <summary>When the store opened, as <see cref="Environment.TickCount64"/> counts.</summary>
  internal long OpenedTicks { get; } = Environment.TickCount64;

  /// <summary>Runs after each blob's record a change wrote or deleted, with its key and its new record, null for none.</summary>
  internal Action<byte[], BlobRecord> BlobChanged { get; set; }

  internal bool IsDeleted => deleted;

  /// <summary>
  /// Whether a change failed and may have been stored, in whole or in part. A store that opens finds what became of it,
  /// and finishes it if its intent was written. This one takes no more changes, which the intent's replay would write
  /// over, and reclaims nothing.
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
    ThrowUnlessWritable();
    BlobNames.ValidateBlob(name);
  }

  /// <summary>Checks that the container takes writes.</summary>
  internal void ThrowUnlessWritable()
  {
    ThrowIfDeleted();
    ThrowIfUnfinished();
  }

  void ThrowIfUnfinished()
  {
    if (unfinished)
      throw new InvalidOperationException($"Restart the server to recover an unfinished change in container '{Name}'.");
  }

  /// <summary>Reads the record of the blob under a key; null if none is there.</summary>
  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal BlobRecord Find(byte[] key) => Records.TryGet(key, out var value) ? Decode(key, value, BlobRecord.Decode) : null;

  internal delegate T Decoder<T>(ReadOnlySpan<byte> key, byte[] value);

  /// <summary>Decodes a record, and logs one that cannot be read before it throws.</summary>
  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal T Decode<T>(ReadOnlySpan<byte> key, byte[] value, Decoder<T> decode)
  {
    try
    {
      return decode(key, value);
    }
    catch (BlobCorruptionException)
    {
      Damage.Report(key);
      throw;
    }
  }

  /// <summary>Decodes a record; null for one that cannot be read, which it logs.</summary>
  internal T TryDecode<T>(ReadOnlySpan<byte> key, byte[] value, Decoder<T> decode) where T : class
  {
    try
    {
      return decode(key, value);
    }
    catch (BlobCorruptionException)
    {
      Damage.Report(key);
      return null;
    }
  }

  /// <summary>
  /// Reads the record a write replaces; null if no blob is under the key, or for a record that cannot be read, which
  /// the write replaces as well.
  /// </summary>
  internal BlobRecord FindReplaced(byte[] key, out bool exists)
  {
    exists = Records.TryGet(key, out var value);
    return exists ? TryDecode(key, value, BlobRecord.Decode) : null;
  }

  /// <summary>The parts of a version, in the order of their numbers.</summary>
  /// <exception cref="BlobCorruptionException">The record of a part cannot be read.</exception>
  internal SortedDictionary<int, BlobPartRecord> ReadParts(Guid writeId)
  {
    var parts = new SortedDictionary<int, BlobPartRecord>();
    foreach (var (number, part) in FindParts(writeId))
      parts[number] = part ?? throw new BlobCorruptionException($"The record of {BlobKeys.Describe(BlobKeys.OfPart(writeId, number))} is malformed.");
    return parts;
  }

  /// <summary>The parts of a version, in the order of their numbers, with null for a record that cannot be read.</summary>
  internal List<(int Number, BlobPartRecord Part)> FindParts(Guid writeId)
  {
    var parts = new List<(int, BlobPartRecord)>();
    var range = BlobKeys.PartsOf(writeId);
    using var iterator = Records.CreateIterator();
    iterator.Seek(range.Lower);
    while (iterator.Next() && range.Contains(iterator.CurrentKey))
      parts.Add((BlobKeys.ParsePart(iterator.CurrentKey).Number, TryDecode(iterator.CurrentKey, iterator.CurrentValue, BlobPartRecord.Decode)));
    return parts;
  }

  /// <summary>Checks a request's conditions against the blob under a key as it is.</summary>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  internal static void Check(BlobConditions conditions, BlobRecord existing, byte[] key)
  {
    if (conditions == null)
      return;
    if (conditions.IfMatch != null && (existing == null ||
        conditions.IfMatch != BlobConditions.AnyVersion && conditions.IfMatch != existing.VersionTag))
      throw new BlobConditionFailedException(existing == null
          ? $"The {BlobKeys.Describe(key)} does not exist."
          : $"The {BlobKeys.Describe(key)} has the version tag '{existing.VersionTag}', not '{conditions.IfMatch}'.");
    if (conditions.IfNoneMatch != null && existing != null &&
        (conditions.IfNoneMatch == BlobConditions.AnyVersion || conditions.IfNoneMatch == existing.VersionTag))
      throw new BlobConditionFailedException(conditions.IfNoneMatch == BlobConditions.AnyVersion
          ? $"The {BlobKeys.Describe(key)} exists."
          : $"The {BlobKeys.Describe(key)} has the version tag '{existing.VersionTag}'.");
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
    if (changes.Items.Count == 0)
      return;
    var admitted = Admit(changes);
    if (admitted.Items.Count == 1)
      ApplyOne(admitted);
    else
      ApplyWithIntent(admitted);
  }

  /// <summary>
  /// Applies many changes, each as <see cref="Apply(BlobChanges)"/> would, under the locks of all the blobs they
  /// change. Those of one key share a write, so in one call these either all put records or all delete them. Changes are refused only before any is written, so a refusal
  /// is certain: its change was not applied. After a failure of another kind, any of the changes may have been.
  /// </summary>
  /// <param name="count">The number of changes, which change different blobs.</param>
  /// <param name="change">Makes a change from its index; null for none. It may refuse it, as the container's quota may.</param>
  /// <param name="refuse">Takes the index of a change refused, and why.</param>
  internal void ApplyMany(int count, Func<int, BlobChanges> change, Action<int, Exception> refuse)
  {
    var single = new List<AdmittedChange>(count);
    // The changes of several keys, as those that keep an earlier version, need an intent each.
    var others = new Queue<AdmittedChange>();
    try
    {
      for (var index = 0; index < count; ++index)
      {
        try
        {
          if (change(index) is not { } changes)
            continue;
          var admitted = Admit(changes);
          if (admitted.Items.Count == 1)
            single.Add(admitted);
          else
            others.Enqueue(admitted);
        }
        catch (Exception error) when (WireErrors.IsRefusal(error))
        {
          refuse(index, error);
        }
      }
    }
    catch
    {
      foreach (var admitted in single.Concat(others))
        Release(admitted);
      throw;
    }
    try
    {
      if (single.Count == 1)
        ApplyOne(single[0]);
      else if (single.Count > 1)
        WriteMany(single);
      while (others.TryDequeue(out var next))
        ApplyWithIntent(next);
    }
    catch
    {
      foreach (var admitted in others)
        Release(admitted);
      throw;
    }
  }

  /// <summary>A change the quota has reserved room for and whose new extents are counted in, with what its keys held and what they get.</summary>
  readonly record struct AdmittedChange(List<BlobChanges.Change> Items, object[] Olds, byte[][] Encoded, ChangeUsage Usage);

  AdmittedChange Admit(BlobChanges changes)
  {
    ThrowIfUnfinished();
    var items = changes.Items;
    var olds = ReadOlds(items);
    var usage = UsageOf(items, olds);
    Counts.Reserve(usage.Change);
    var counted = 0;
    try
    {
      for (; counted < items.Count; ++counted)
        if (items[counted].Extents is { } extents)
          Volumes.Account(extents);
      var encoded = new byte[items.Count][];
      for (var i = 0; i < encoded.Length; ++i)
        encoded[i] = items[i].Encoded;
      return new AdmittedChange(items, olds, encoded, usage);
    }
    catch
    {
      Unaccount(items, counted);
      Counts.Settle(usage.Change, committed: false);
      throw;
    }
  }

  void Unaccount(List<BlobChanges.Change> items, int count)
  {
    for (var i = 0; i < count; ++i)
      if (items[i].Extents is { } extents)
        Volumes.Unaccount(extents);
  }

  /// <summary>Counts an admitted change that applied.</summary>
  void Complete(AdmittedChange change)
  {
    Counts.Settle(change.Usage.Change, committed: true);
    Count(change.Items, change.Olds, change.Usage);
  }

  /// <summary>Gives back what an admitted change took that certainly did not apply.</summary>
  void Release(AdmittedChange change)
  {
    Counts.Settle(change.Usage.Change, committed: false);
    Unaccount(change.Items, change.Items.Count);
  }

  /// <summary>
  /// Settles a change whose write failed. One that may have been stored ends the changes of the store, and keeps the
  /// room and the extents it took and those of the records it replaces, since a restart can find either.
  /// </summary>
  void Fail(AdmittedChange change, bool maybeStored)
  {
    if (maybeStored)
      unfinished = true;
    else
      Release(change);
  }

  void ApplyOne(AdmittedChange change)
  {
    var (key, value) = (change.Items[0].Key, change.Encoded[0]);
    try
    {
      Write(key, value);
    }
    catch
    {
      Fail(change, MayHold(key, value));
      throw;
    }
    Complete(change);
  }

  void WriteMany(List<AdmittedChange> changes)
  {
    // Neighbouring keys share work in the tree.
    changes.Sort(static (a, b) => a.Items[0].Key.AsSpan().SequenceCompareTo(b.Items[0].Key));
    var keys = new byte[changes.Count][];
    var values = new byte[changes.Count][];
    for (var i = 0; i < keys.Length; ++i)
      (keys[i], values[i]) = (changes[i].Items[0].Key, changes[i].Encoded[0]);
    try
    {
      if (values[0] == null)
        Records.DeleteMany(keys);
      else
        Records.UpsertMany(keys, values);
    }
    catch
    {
      for (var i = 0; i < keys.Length; ++i)
        Fail(changes[i], MayHold(keys[i], values[i]));
      throw;
    }
    foreach (var change in changes)
      Complete(change);
  }

  void ApplyWithIntent(AdmittedChange change)
  {
    var intended = false;
    byte[] intent = null, intentValue = null;
    try
    {
      var encoded = new (byte[] Key, byte[] Value)[change.Items.Count];
      for (var i = 0; i < encoded.Length; ++i)
        encoded[i] = (change.Items[i].Key, change.Encoded[i]);
      intent = BlobKeys.OfIntent(Interlocked.Increment(ref lastIntent));
      intentValue = BlobChanges.EncodeIntent(encoded);
      Records.Upsert(intent, intentValue);
      // The intent holds the whole change from here on: a store that opens on it finishes it.
      intended = true;
      foreach (var (key, value) in encoded)
        Write(key, value);
      Records.Delete(intent);
    }
    catch
    {
      Fail(change, intended || intentValue != null && MayHold(intent, intentValue));
      throw;
    }
    Complete(change);
  }

  /// <summary>
  /// Whether a write that failed may have been stored. The tree takes a write before its journal does, so one that a
  /// read does not find was not stored. One that it finds may be in the tree alone, and gone after a restart.
  /// </summary>
  bool MayHold(byte[] key, byte[] value)
  {
    try
    {
      return Records.TryGet(key, out var held) ? value != null && held.AsSpan().SequenceEqual(value) : value == null;
    }
    catch (Exception error)
    {
      // The store ends its changes before anything else can fail.
      unfinished = true;
      Blobs.Logger.LogError($"The {BlobKeys.Describe(key)} of container '{Name}' cannot be read after a write of it failed.", error);
      return true;
    }
  }

  /// <summary>
  /// Checks, before a write stores its bytes, that the container's quota has room for the change the write plans to
  /// apply, as the records and the counts hold them now, so a write whose plan does not fit stores none. The change's
  /// admission as it applies decides: writes that run at once may fill the room meanwhile.
  /// </summary>
  /// <remarks>Callers make the plan only for a container that <see cref="HasQuota"/>.</remarks>
  /// <param name="plan">The change the write plans, which it judges as <see cref="Apply"/> would.</param>
  /// <exception cref="BlobQuotaExceededException">The change would take the container past a bound of its quota.</exception>
  internal void ThrowUnlessRoomFor(BlobChanges plan)
  {
    if (Settings.Quota is { } quota)
      Counts.ThrowUnlessRoom(UsageOf(plan.Items, ReadOlds(plan.Items)).Change, quota);
  }

  /// <summary>Whether a quota bounds what the container holds.</summary>
  internal bool HasQuota => Settings.Quota != null;

  void Write(byte[] key, byte[] value)
  {
    if (value == null)
      Records.Delete(key);
    else
      Records.Upsert(key, value);
  }

  object[] ReadOlds(List<BlobChanges.Change> items)
  {
    var olds = new object[items.Count];
    for (var i = 0; i < olds.Length; ++i)
      olds[i] = ReadOld(items[i].Key);
    return olds;
  }

  /// <summary>
  /// What a key holds before a change, as the counts hold it: a blob's or a part's record; null for none and for a key
  /// that counts nothing. A record that cannot be read counts out as a blob or a part of no bytes. If the counts hold
  /// its bytes, as they do for one damaged since, they stay until a start counts the records: too many bytes keep a
  /// volume that nothing uses, too few would delete one in use.
  /// </summary>
  object ReadOld(byte[] key)
  {
    if (!Records.TryGet(key, out var value))
      return null;
    return BlobKeys.KindOf(key) switch
    {
      BlobKeys.Blob or BlobKeys.Version or BlobKeys.Stage => TryDecode(key, value, BlobRecord.Decode) ?? BlobRecord.Unreadable,
      BlobKeys.Part => TryDecode(key, value, BlobPartRecord.Decode) ?? BlobPartRecord.Unreadable,
      _ => null
    };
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
  ChangeUsage UsageOf(List<BlobChanges.Change> items, object[] olds)
  {
    HashSet<Guid> beginning = null;
    HashSet<Guid> ending = null;
    foreach (var item in items)
    {
      if (BlobKeys.KindOf(item.Key) != BlobKeys.Upload)
        continue;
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
  void Count(List<BlobChanges.Change> items, object[] olds, ChangeUsage usage)
  {
    if (usage.Pending != null)
      foreach (var (writeId, bytes) in usage.Pending)
        Counts.AddPending(writeId, bytes);
    if (usage.Ended != null)
      foreach (var writeId in usage.Ended)
        Counts.EndPending(writeId);
    for (var index = 0; index < items.Count; ++index)
    {
      if (olds[index] is BlobRecord old)
        Counts.Remove(items[index].Key, old);
      if (items[index].Value is BlobRecord record)
        Counts.Add(items[index].Key, record);
    }
    for (var index = 0; index < items.Count; ++index)
    {
      var item = items[index];
      if (ReferenceEquals(olds[index], BlobRecord.Unreadable) || ReferenceEquals(olds[index], BlobPartRecord.Unreadable))
        Damage.Clear(item.Key);
      switch (olds[index])
      {
        case BlobRecord old:
          if (old.Extents != null)
            Volumes.Unaccount(old.Extents);
          // A version a change moved, as to an earlier version's key or another name, keeps its parts.
          if (old.HasPartRecords && !KeepsParts(items, old.WriteId))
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

  /// <summary>Whether a change leaves a record that holds the parts of a version.</summary>
  static bool KeepsParts(List<BlobChanges.Change> items, Guid writeId)
  {
    foreach (var item in items)
      if (item.Value is BlobRecord { HasPartRecords: true } record && record.WriteId == writeId)
        return true;
    return false;
  }

  /// <summary>
  /// Finishes the intents a store that stopped left, in the order they were written, as the store opens and before it
  /// reads any other record: each key is written as its intent says, which a change that applied in part writes again
  /// to the same values, then the intent goes. Returns whether any changed records.
  /// </summary>
  internal bool FinishIntents()
  {
    var intents = new List<(byte[] Key, byte[] Value)>();
    using (var iterator = Records.CreateIterator())
    {
      iterator.Seek(BlobKeys.EveryIntent.Lower);
      while (iterator.Next() && BlobKeys.EveryIntent.Contains(iterator.CurrentKey))
        intents.Add((iterator.CurrentKey.ToArray(), iterator.CurrentValue));
    }
    var changed = false;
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
      changed = true;
      foreach (var (target, bytes) in changes)
        Write(target, bytes);
      Records.Delete(key);
    }
    return changed;
  }
}
