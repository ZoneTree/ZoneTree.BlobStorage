using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;
using ZoneTree.Threading;

namespace ZoneTree.BlobStorage.Server;

/// <summary>The parts of a new version's record, before its creation time is known.</summary>
internal readonly record struct BlobRecordValues(BlobUploadOptions Options, Guid WriteId, long Size, ulong Checksum, long Now)
{
  internal ReadOnlyMemory<byte> Bytes { get; init; }
  internal BlobExtentLocation[] Extents { get; init; }
  internal BlobPartSummary[] Parts { get; init; }
  internal BlobLink? Link { get; init; }

  /// <summary>The appends of an append blob, whose parts are under the write; null for another blob.</summary>
  internal int? Appends { get; init; }

  /// <summary>The version's record, which keeps the creation time of the version it replaces.</summary>
  internal BlobRecord Build(BlobRecord existing) => new()
  {
    Kind = Appends != null ? BlobKind.Appends : Parts != null ? BlobKind.Parts : Extents != null ? BlobKind.Extents : BlobKind.Inline,
    Size = Size, WriteId = WriteId, ContentType = Options?.ContentType, Checksum = Checksum,
    CreatedTicks = existing?.CreatedTicks ?? Now, ModifiedTicks = Now,
    Metadata = Options?.Metadata ?? BlobRecord.NoMetadata,
    Link = Link, Bytes = Bytes, Extents = Extents, Parts = Parts, Appends = Appends ?? 0
  };
}

/// <summary>
/// Protects volume bytes with a flush or a recovery copy before publishing the blob record. Inline bytes travel with the record.
/// Checks conditions and replaces the record under the key lock, retaining history when versioning is enabled.
/// </summary>
internal sealed class BlobWrites(BlobStoreCore core, BlobVersions versions) : BlobStorePart(core)
{
  /// <summary>The most records of a batch that go in one write. It holds the locks of all of them, which other blobs share.</summary>
  const int CommitGroup = 64;

  /// <summary>The most entries a group of a batch passes over because their locks are held, before it goes without them.</summary>
  const int MostPassedOver = 16;

  /// <summary>A blob of a batch whose bytes are stored and whose record is not yet.</summary>
  readonly record struct PreparedWrite(byte[] Key, BlobConditions Conditions, BlobRecordValues Values);

  /// <summary>Stores a blob from bytes the request carries: in its record when small, else in volume extents.</summary>
  internal async Task<BlobProperties> PutAsync(string name, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content,
      CancellationToken cancellationToken)
  {
    var stored = await StoreAsync(CheckPut(name, options), options, checksum, content, link: null, cancellationToken).ConfigureAwait(false);
    return stored.Properties(Name, name, null);
  }

  /// <summary>
  /// Stores many blobs, each as a request of its own would: one that is refused leaves the others as they are, and its
  /// outcome says why. The bytes in volumes are written at once and share flushes. The records follow in groups, each
  /// one write of the tree, and share one sync of the WAL.
  /// </summary>
  /// <remarks>Any other failure ends the batch, and any of its blobs may have been stored.</remarks>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  internal async Task<WireUploadOutcome[]> PutManyAsync(WireUploadEntry[] entries, CancellationToken cancellationToken)
  {
    var outcomes = new WireUploadOutcome[entries.Length];
    var writes = new PreparedWrite[entries.Length];
    // The volumes stay open until the records point at the extents, so compaction cannot retire them first.
    var holds = new BlobVolumeHolds[entries.Length];

    async Task PrepareOneAsync(int index)
    {
      var (name, options, checksum, content) = entries[index];
      try
      {
        var key = CheckPut(name, options);
        writes[index] = new(key, options?.Conditions,
            await PrepareAsync(key, options, checksum, content, link: null, holds[index] = NewHolds(content), batched: true, cancellationToken).ConfigureAwait(false));
      }
      catch (Exception error) when (WireErrors.IsRefusal(error))
      {
        outcomes[index] = WireUploadOutcome.Refused(error);
      }
    }

    try
    {
      var running = new List<Task>();
      for (var index = 0; index < entries.Length; ++index)
      {
        var prepared = PrepareOneAsync(index);
        if (!prepared.IsCompletedSuccessfully)
          running.Add(prepared);
      }
      // The contents are in the request's buffer, so every write ends before the request does.
      await Task.WhenAll(running).ConfigureAwait(false);

      var pending = new List<int>(entries.Length);
      for (var index = 0; index < entries.Length; ++index)
        if (outcomes[index].ErrorCode == null)
          pending.Add(index);
      await CommitManyAsync(pending, index => writes[index].Key, group => Replace(writes, group, outcomes), cancellationToken).ConfigureAwait(false);
    }
    finally { BlobVolumeHolds.DisposeAll(holds); }
    await SyncIfFullAsync().ConfigureAwait(false);
    return outcomes;
  }

  /// <summary>Replaces the blobs of a group, under their locks, where their conditions hold, in one write.</summary>
  void Replace(PreparedWrite[] writes, List<int> group, WireUploadOutcome[] outcomes)
  {
    var records = new BlobRecord[group.Count];
    Core.ApplyMany(group.Count, i =>
    {
      var (key, conditions, values) = writes[group[i]];
      var existing = Core.FindReplaced(key, out _);
      BlobStoreCore.Check(conditions, existing, key);
      var stored = records[i] = values.Build(existing);
      return versions.Replace(new BlobChanges(), key, existing, stored, stored.ModifiedTicks);
    }, (i, error) =>
    {
      outcomes[group[i]] = WireUploadOutcome.Refused(error);
      records[i] = null;
    });
    for (var i = 0; i < records.Length; ++i)
    {
      if (records[i] is not { } stored)
        continue;
      Counts.Uploaded(stored.Size);
      outcomes[group[i]] = new(stored.Properties(null, null, null), null, null);
    }
  }

  /// <summary>Commits the pending entries of a batch in groups, each under the locks of all its entries.</summary>
  /// <param name="pending">The entries, by their indexes.</param>
  /// <param name="keyOf">The key of the blob an entry changes.</param>
  /// <param name="commit">Commits a group, without waiting for anything.</param>
  /// <param name="cancellationToken">Cancels the wait for a lock.</param>
  async Task CommitManyAsync(List<int> pending, Func<int, byte[]> keyOf, Action<List<int>> commit, CancellationToken cancellationToken)
  {
    while (pending.Count != 0)
    {
      // The entries a group passes over wait until the others are done.
      var passed = new List<int>();
      for (var next = 0; next < pending.Count;)
        next = await CommitGroupAsync(pending, next, passed, keyOf, commit, cancellationToken).ConfigureAwait(false);
      pending = passed;
    }
  }

  /// <summary>
  /// Commits a group of the pending entries, from the next one on, and returns where the group after it begins. It
  /// waits for the lock of the first alone, and passes over those whose locks are held: waiting for one lock while it
  /// holds many would hold up every other writer. A name given twice is passed over as well, so it is changed twice.
  /// </summary>
  async Task<int> CommitGroupAsync(List<int> pending, int next, List<int> passed, Func<int, byte[]> keyOf, Action<List<int>> commit,
      CancellationToken cancellationToken)
  {
    using (await Records.LockAsync(keyOf(pending[next]), cancellationToken).ConfigureAwait(false))
    {
      // From here on nothing awaits, so the thread that takes the other locks releases them.
      var group = new List<int>(CommitGroup) { pending[next++] };
      var locks = new List<HybridLockScope>(CommitGroup);
      try
      {
        for (var most = passed.Count + MostPassedOver; next < pending.Count && group.Count < CommitGroup && passed.Count < most; ++next)
        {
          if (Records.TryLock(keyOf(pending[next]), out var held))
          {
            locks.Add(held);
            group.Add(pending[next]);
          }
          else
            passed.Add(pending[next]);
        }
        Core.ThrowIfDeleted();
        commit(group);
      }
      finally
      {
        foreach (var held in locks)
          held.Dispose();
      }
    }
    return next;
  }

  /// <summary>Checks a request to store a blob before any of its bytes are, and returns the blob's key.</summary>
  byte[] CheckPut(string name, BlobUploadOptions options)
  {
    Core.ThrowUnlessWritable(name);
    BlobNames.ValidateUpload(options);
    var key = BlobKeys.OfBlob(name);
    // The conditions are checked again when the record is stored.
    if (options?.Conditions != null)
      BlobStoreCore.Check(options.Conditions, Core.FindReplaced(key, out _), key);
    return key;
  }

  /// <summary>Stores a blob and returns its record.</summary>
  internal async ValueTask<BlobRecord> StoreAsync(byte[] key, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content, BlobLink? link,
      CancellationToken cancellationToken)
  {
    // The volumes stay open until the record points at the extents, so compaction cannot retire them first.
    using var holds = NewHolds(content);
    var values = await PrepareAsync(key, options, checksum, content, link, holds, batched: false, cancellationToken).ConfigureAwait(false);
    return await CommitAsync(key, options?.Conditions, values, cancellationToken).ConfigureAwait(false);
  }

  bool IsInline(ReadOnlyMemory<byte> content) => content.Length <= Options.InlineSize;

  /// <summary>The holds of a blob's volumes; null for one whose bytes go in its record.</summary>
  BlobVolumeHolds NewHolds(ReadOnlyMemory<byte> content) => IsInline(content) ? null : new();

  /// <summary>
  /// Checks a blob's bytes and stores those too large for its record in volumes, which the holds keep open. No record
  /// points at them yet. The values of a small blob point at the request's bytes, which its record's encoding copies.
  /// </summary>
  async ValueTask<BlobRecordValues> PrepareAsync(byte[] key, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content, BlobLink? link,
      BlobVolumeHolds holds, bool batched, CancellationToken cancellationToken)
  {
    if (content.Length > WireBlobs.MaximumPieceBytes)
      throw new ArgumentException($"A blob in one request has at most {WireBlobs.MaximumPieceBytes} bytes.", nameof(content));
    var actual = XxHash3.HashToUInt64(content.Span);
    WireBlobs.ExpectChecksum(BlobKeys.TextOf(key), checksum, actual);
    var writeId = BlobKeys.KindOf(key) == BlobKeys.Stage ? BlobKeys.ParseStage(key) : Guid.NewGuid();
    var values = new BlobRecordValues(options, writeId, content.Length, actual, DateTime.UtcNow.Ticks) { Link = link };
    // The quota is checked before the bytes are stored; the admission of the record decides.
    if (Core.HasQuota)
      Core.ThrowUnlessRoomFor(versions.PlanReplacing(key, values));
    if (IsInline(content))
      return values with { Bytes = content };
    var extents = new BlobExtentLocation[BlobExtentFormat.Extents(content.Length)];
    var writer = Core.Writer;
    for (var index = 0; index < extents.Length; ++index)
    {
      var payload = BlobExtentFormat.PayloadOf(content, index);
      var header = BlobExtentFormat.CreateHeader(key, writeId, index, payload.Span);
      extents[index] = await writer.AppendAsync(header, payload, holds, cancellationToken, batched).ConfigureAwait(false);
    }
    return values with { Extents = extents };
  }

  /// <summary>
  /// Replaces the current blob if the conditions hold and returns the new record.
  /// </summary>
  internal async ValueTask<BlobRecord> CommitAsync(byte[] key, BlobConditions conditions, BlobRecordValues values, CancellationToken cancellationToken)
  {
    var stored = await ReplaceAsync(key, conditions, values, cancellationToken).ConfigureAwait(false);
    return await AcknowledgeAsync(stored).ConfigureAwait(false);
  }

  /// <summary>
  /// Replaces the current blob if the conditions hold, without the WAL sync policy: the blob exists once this returns,
  /// and the caller acknowledges it.
  /// </summary>
  internal async ValueTask<BlobRecord> ReplaceAsync(byte[] key, BlobConditions conditions, BlobRecordValues values, CancellationToken cancellationToken)
  {
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var existing = Core.FindReplaced(key, out _);
      BlobStoreCore.Check(conditions, existing, key);
      var stored = values.Build(existing);
      Core.Apply(versions.Replace(new BlobChanges(), key, existing, stored, stored.ModifiedTicks));
      return stored;
    }
  }

  /// <summary>Applies the WAL sync policy to a blob that was replaced, and counts its upload.</summary>
  internal async ValueTask<BlobRecord> AcknowledgeAsync(BlobRecord stored)
  {
    await SyncIfFullAsync().ConfigureAwait(false);
    Counts.Uploaded(stored.Size);
    return stored;
  }

  /// <summary>Reads the properties of the blob under a key.</summary>
  /// <exception cref="BlobNotFoundException">No blob is under the key.</exception>
  internal BlobProperties Head(byte[] key)
  {
    Core.ThrowIfDeleted();
    return (Core.Find(key) ?? throw Core.NotFound(key)).Properties(Name, key);
  }

  /// <summary>
  /// Deletes a blob if the conditions hold. Returns false if the name is absent.
  /// While the container keeps earlier versions, the version deleted is kept, with a delete marker after it.
  /// </summary>
  internal async Task<bool> DeleteAsync(string name, BlobConditions conditions, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    var key = BlobKeys.OfBlob(name);
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      if (PlanDelete(key, conditions) is not { } changes)
        return false;
      Core.Apply(changes);
    }
    await SyncIfFullAsync().ConfigureAwait(false);
    Counts.Deleted();
    return true;
  }

  /// <summary>The change that deletes the blob under a key, under its lock; null if none is there.</summary>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  BlobChanges PlanDelete(byte[] key, BlobConditions conditions)
  {
    var existing = Core.FindReplaced(key, out var exists);
    BlobStoreCore.Check(conditions, existing, key);
    return exists ? PlanDelete(key, existing) : null;
  }

  /// <summary>The change that deletes a blob, under its lock, from its record; null for one that cannot be read.</summary>
  BlobChanges PlanDelete(byte[] key, BlobRecord existing)
  {
    var now = DateTime.UtcNow.Ticks;
    var changes = new BlobChanges();
    var kept = versions.Keep(changes, key, existing, now);
    changes.Delete(key);
    if (kept)
      BlobVersions.MarkDeleted(changes, BlobKeys.NameOf(key), now);
    return changes;
  }

  /// <summary>
  /// Deletes many blobs, each as a request of its own would: one that is refused leaves the others as they are, and its
  /// outcome says why. The deletes go in groups, each one write of the tree unless earlier versions are kept, and share
  /// one sync of the WAL.
  /// </summary>
  /// <remarks>Any other failure ends the batch, and any of its blobs may have been deleted.</remarks>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  internal async Task<WireDeleteOutcome[]> DeleteManyAsync(BlobDeletion[] blobs, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable();
    var outcomes = new WireDeleteOutcome[blobs.Length];
    var keys = new byte[blobs.Length][];
    var pending = new List<int>(blobs.Length);
    for (var index = 0; index < blobs.Length; ++index)
    {
      try
      {
        BlobNames.ValidateBlob(blobs[index].Name);
        keys[index] = BlobKeys.OfBlob(blobs[index].Name);
        pending.Add(index);
      }
      catch (ArgumentException error)
      {
        outcomes[index] = WireDeleteOutcome.Refused(error);
      }
    }
    await CommitManyAsync(pending, index => keys[index], group =>
    {
      Core.ApplyMany(group.Count, i =>
      {
        var changes = PlanDelete(keys[group[i]], blobs[group[i]].Conditions);
        outcomes[group[i]] = new(changes != null, null, null);
        return changes;
      }, (i, error) => outcomes[group[i]] = WireDeleteOutcome.Refused(error));
      foreach (var index in group)
        if (outcomes[index].Deleted)
          Counts.Deleted();
    }, cancellationToken).ConfigureAwait(false);
    await SyncIfFullAsync().ConfigureAwait(false);
    return outcomes;
  }

  /// <summary>
  /// Deletes the blobs under many keys that a test still lets go under their locks, in groups as
  /// <see cref="DeleteManyAsync"/> does, and returns how many. Those whose records cannot be read stay. The caller syncs
  /// the WAL.
  /// </summary>
  internal async Task<int> DeleteWhereAsync(List<byte[]> keys, Func<byte[], BlobRecord, bool> test, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable();
    var total = 0;
    await CommitManyAsync([.. Enumerable.Range(0, keys.Count)], index => keys[index], group =>
    {
      var deleted = new bool[group.Count];
      Core.ApplyMany(group.Count, i =>
      {
        var key = keys[group[i]];
        if (Core.FindReplaced(key, out _) is not { } existing || !test(key, existing))
          return null;
        deleted[i] = true;
        return PlanDelete(key, existing);
      }, (i, error) =>
      {
        deleted[i] = false;
        Blobs.Logger.LogWarning($"Could not delete the {BlobKeys.Describe(keys[group[i]])} of container '{Name}': {error.Message}");
      });
      foreach (var gone in deleted)
      {
        if (!gone)
          continue;
        Counts.Deleted();
        ++total;
      }
    }, cancellationToken).ConfigureAwait(false);
    return total;
  }

  /// <summary>
  /// Lists a page of blobs, and of prefixes up to a delimiter, in name order. Blobs whose records cannot be read are
  /// logged and left out.
  /// </summary>
  internal BlobListing List(string prefix, string delimiter, int pageSize, string token)
  {
    Core.ThrowIfDeleted();
    ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1, nameof(pageSize));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, BlobListOptions.MaximumPageSize, nameof(pageSize));
    if (delimiter?.Length == 0)
      throw new ArgumentException("A delimiter is nonempty.", nameof(delimiter));
    BlobNames.ValidateListing(prefix, delimiter);
    prefix ??= string.Empty;
    var blobs = BlobKeys.BlobsUnder(prefix);
    // A page resumes at the name the one before stopped at, which is never before the prefix's names.
    var start = blobs.Lower;
    if (token != null && BlobKeys.OfBlob(ReadToken(token)) is var resumed && resumed.AsSpan().SequenceCompareTo(start) > 0)
      start = resumed;
    var items = new List<BlobItem>();
    var prefixes = new List<string>();
    string next = null;
    using (var iterator = Records.CreateIterator())
    {
      iterator.Seek(start);
      while (iterator.Next())
      {
        if (!blobs.Contains(iterator.CurrentKey))
          break;
        var name = BlobKeys.NameOf(iterator.CurrentKey);
        if (items.Count + prefixes.Count == pageSize)
        {
          next = name;
          break;
        }
        var at = delimiter == null ? -1 : name.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
        if (at < 0)
        {
          try
          {
            items.Add(BlobRecord.DecodeItem(name, iterator.CurrentValue));
          }
          catch (BlobCorruptionException)
          {
            Core.Damage.Report(iterator.CurrentKey);
          }
          continue;
        }
        var group = name[..(at + delimiter.Length)];
        prefixes.Add(group);
        // The listing goes on after every name the group holds.
        iterator.Seek(BlobKeys.BlobsUnder(group).Upper);
      }
    }
    return new BlobListing(items, prefixes, next == null ? null : WriteToken(next));
  }

  static string WriteToken(string name) => Convert.ToBase64String(FormatBytes.Of(name, static (writer, name) =>
  {
    writer.WriteByte(TokenFormat);
    writer.WriteString(name);
  }));

  static string ReadToken(string token)
  {
    try
    {
      return FormatBytes.Read(Convert.FromBase64String(token), static (ref FormatReader reader) =>
      {
        reader.ReadFormat(TokenFormat, "A continuation token");
        return reader.ReadString() ?? throw FormatReader.Malformed();
      });
    }
    catch (Exception error) when (error is FormatException or InvalidDataException)
    {
      throw new ArgumentException("The continuation token is not one a listing gave.", nameof(token));
    }
  }

  const byte TokenFormat = 1;
}
