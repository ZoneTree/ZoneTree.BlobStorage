using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;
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
    Metadata = Options?.Metadata ?? new Dictionary<string, string>(0, StringComparer.Ordinal),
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
    var values = new BlobRecordValues[entries.Length];
    // The volumes stay open until the records point at the extents, so compaction cannot retire them first.
    var holds = new BlobVolumeHolds[entries.Length];

    async Task PrepareOneAsync(int index)
    {
      var (name, options, checksum, content) = entries[index];
      try
      {
        var key = CheckPut(name, options);
        values[index] = await PrepareAsync(key, options, checksum, content, link: null, holds[index] = new(), cancellationToken).ConfigureAwait(false);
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
      while (pending.Count != 0)
        await CommitSomeAsync(entries, values, pending, outcomes, cancellationToken).ConfigureAwait(false);
    }
    finally { BlobVolumeHolds.DisposeAll(holds); }
    await SyncIfFullAsync(cancellationToken).ConfigureAwait(false);
    return outcomes;
  }

  /// <summary>
  /// Replaces some of the blobs of the pending entries, where their conditions hold, in one write, and takes them from
  /// the list. It waits for the lock of the first alone, and adds others whose locks are free: waiting for one lock while
  /// it holds many would hold up every other writer. A name given twice is left for a later write.
  /// </summary>
  async Task CommitSomeAsync(WireUploadEntry[] entries, BlobRecordValues[] values, List<int> pending, WireUploadOutcome[] outcomes,
      CancellationToken cancellationToken)
  {
    var group = new List<(int Index, byte[] Key, BlobRecord Stored)>(CommitGroup);
    var firstKey = BlobKeys.OfBlob(entries[pending[0]].Name);
    using (await Records.LockAsync(firstKey, cancellationToken).ConfigureAwait(false))
    {
      // From here on nothing awaits, so the thread that takes the other locks releases them.
      var locks = new List<HybridLockScope>(CommitGroup);
      try
      {
        group.Add((pending[0], firstKey, null));
        var left = 0;
        for (var i = 1; i < pending.Count; ++i)
        {
          if (group.Count < CommitGroup && BlobKeys.OfBlob(entries[pending[i]].Name) is var key && Records.TryLock(key, out var held))
          {
            locks.Add(held);
            group.Add((pending[i], key, null));
          }
          else
            pending[left++] = pending[i];
        }
        pending.RemoveRange(left, pending.Count - left);
        Core.ThrowIfDeleted();
        Core.ApplyMany(group.Count, i =>
        {
          var (index, key, _) = group[i];
          var existing = Core.FindReplaced(key, out _);
          BlobStoreCore.Check(entries[index].Options?.Conditions, existing, key);
          var stored = values[index].Build(existing);
          group[i] = (index, key, stored);
          return versions.Replace(new BlobChanges(), key, existing, stored, stored.ModifiedTicks);
        }, (i, error) =>
        {
          outcomes[group[i].Index] = WireUploadOutcome.Refused(error);
          group[i] = default;
        });
      }
      finally
      {
        foreach (var held in locks)
          held.Dispose();
      }
    }
    foreach (var (index, _, stored) in group)
    {
      if (stored == null)
        continue;
      Counts.Uploaded(stored.Size);
      outcomes[index] = new(stored.Properties(null, null, null), null, null);
    }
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
  internal async Task<BlobRecord> StoreAsync(byte[] key, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content, BlobLink? link,
      CancellationToken cancellationToken)
  {
    // The volumes stay open until the record points at the extents, so compaction cannot retire them first.
    using var holds = new BlobVolumeHolds();
    var values = await PrepareAsync(key, options, checksum, content, link, holds, cancellationToken).ConfigureAwait(false);
    return await CommitAsync(key, options?.Conditions, values, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Checks a blob's bytes and stores those too large for its record in volumes, which the holds keep open. No record points at them yet.</summary>
  async Task<BlobRecordValues> PrepareAsync(byte[] key, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content, BlobLink? link,
      BlobVolumeHolds holds, CancellationToken cancellationToken)
  {
    if (content.Length > WireBlobs.MaximumPieceBytes)
      throw new ArgumentException($"A blob in one request has at most {WireBlobs.MaximumPieceBytes} bytes.", nameof(content));
    var actual = XxHash3.HashToUInt64(content.Span);
    WireBlobs.ExpectChecksum(BlobKeys.TextOf(key), checksum, actual);
    var writeId = BlobKeys.KindOf(key) == BlobKeys.Stage ? BlobKeys.ParseStage(key) : Guid.NewGuid();
    var values = new BlobRecordValues(options, writeId, content.Length, actual, DateTime.UtcNow.Ticks) { Link = link };
    // The quota is checked before the bytes are stored; the admission of the record decides.
    Core.ThrowUnlessRoomFor(() => versions.PlanReplacing(key, values));
    if (content.Length <= Options.InlineSize)
      return values with { Bytes = content.ToArray() };
    var extents = new BlobExtentLocation[BlobExtentFormat.Extents(content.Length)];
    var writer = Core.Writer;
    for (var index = 0; index < extents.Length; ++index)
    {
      var payload = BlobExtentFormat.PayloadOf(content, index);
      var header = BlobExtentFormat.CreateHeader(key, writeId, index, payload.Span);
      extents[index] = await writer.AppendAsync(header, payload, holds, cancellationToken).ConfigureAwait(false);
    }
    return values with { Extents = extents };
  }

  /// <summary>
  /// Replaces the current blob if the conditions hold and returns the new record.
  /// </summary>
  internal async Task<BlobRecord> CommitAsync(byte[] key, BlobConditions conditions, BlobRecordValues values, CancellationToken cancellationToken)
  {
    BlobRecord stored;
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var existing = Core.FindReplaced(key, out _);
      BlobStoreCore.Check(conditions, existing, key);
      stored = values.Build(existing);
      Core.Apply(versions.Replace(new BlobChanges(), key, existing, stored, stored.ModifiedTicks));
    }
    await SyncIfFullAsync(cancellationToken).ConfigureAwait(false);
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
      var existing = Core.FindReplaced(key, out var exists);
      BlobStoreCore.Check(conditions, existing, key);
      if (!exists)
        return false;
      var now = DateTime.UtcNow.Ticks;
      var changes = new BlobChanges();
      var kept = versions.Keep(changes, key, existing, now);
      changes.Delete(key);
      if (kept)
        BlobVersions.MarkDeleted(changes, name, now);
      Core.Apply(changes);
    }
    await SyncIfFullAsync(cancellationToken).ConfigureAwait(false);
    Counts.Deleted();
    return true;
  }

  /// <summary>Lists a page of blobs, and of prefixes up to a delimiter, in name order.</summary>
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
        var key = iterator.CurrentKey;
        if (!blobs.Contains(key))
          break;
        var name = BlobKeys.NameOf(key);
        if (items.Count + prefixes.Count == pageSize)
        {
          next = name;
          break;
        }
        var at = delimiter == null ? -1 : name.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
        if (at < 0)
        {
          items.Add(BlobRecord.DecodeItem(key, iterator.CurrentValue));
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
