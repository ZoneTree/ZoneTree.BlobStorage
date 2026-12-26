using System.IO.Hashing;
using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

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
  /// <summary>Stores a blob from bytes the request carries: in its record when small, else in volume extents.</summary>
  internal async Task<BlobProperties> PutAsync(string name, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content,
      CancellationToken cancellationToken)
  {
    var stored = await PutAsync(name, options, checksum, content, sync: true, cancellationToken).ConfigureAwait(false);
    return stored.Properties(Name, name, null);
  }

  /// <summary>
  /// Stores many blobs, each as a request of its own would: a blob that fails leaves the others as they are, and
  /// its outcome says why. They run at once, so those in volumes share flushes, and share one sync of the WAL.
  /// </summary>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  internal async Task<WireUploadOutcome[]> PutManyAsync(WireUploadEntry[] entries, CancellationToken cancellationToken)
  {
    var outcomes = new WireUploadOutcome[entries.Length];

    async Task PutOneAsync(int index)
    {
      var (name, options, checksum, content) = entries[index];
      try
      {
        var stored = await PutAsync(name, options, checksum, content, sync: false, cancellationToken).ConfigureAwait(false);
        outcomes[index] = new(stored.Properties(null, null, null), null, null);
      }
      catch (Exception error) when (error is not (OperationCanceledException or BlobContainerNotFoundException))
      {
        var code = WireErrors.CodeOf(error);
        var failed = code == SocketProtocolError.HandlerFailed;
        if (failed)
          Blobs.Logger.LogError($"Failed to store a blob of a batch in container '{Name}'.", error);
        outcomes[index] = new(null, code, failed ? "Storage operation failed." : error.Message);
      }
    }

    var running = new List<Task>();
    for (var index = 0; index < entries.Length; ++index)
    {
      var put = PutOneAsync(index);
      if (!put.IsCompletedSuccessfully)
        running.Add(put);
    }
    // The contents are in the request's buffer, so every write ends before the request does.
    await Task.WhenAll(running).ConfigureAwait(false);
    await SyncIfFullAsync(cancellationToken).ConfigureAwait(false);
    return outcomes;
  }

  async Task<BlobRecord> PutAsync(string name, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content, bool sync,
      CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    BlobNames.ValidateUpload(options);
    // The conditions are checked before any bytes are stored, and again when the record is.
    var key = BlobKeys.OfBlob(name);
    if (options?.Conditions != null)
      BlobStoreCore.Check(options.Conditions, Core.FindReplaced(key, out _), key);
    return await StoreAsync(key, options, checksum, content, link: null, sync, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Stores a blob and returns its record. Without the sync, the caller applies the WAL sync policy.</summary>
  internal async Task<BlobRecord> StoreAsync(byte[] key, BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content, BlobLink? link,
      bool sync, CancellationToken cancellationToken)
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
      return await CommitAsync(key, options?.Conditions, values with { Bytes = content.ToArray() }, sync, cancellationToken).ConfigureAwait(false);
    // The volumes stay open until the record points at the extents, so compaction cannot retire them first.
    using var holds = new BlobVolumeHolds();
    var extents = new BlobExtentLocation[BlobExtentFormat.Extents(content.Length)];
    var writer = Core.Writer;
    for (var index = 0; index < extents.Length; ++index)
    {
      var payload = BlobExtentFormat.PayloadOf(content, index);
      var header = BlobExtentFormat.CreateHeader(key, writeId, index, payload.Span);
      extents[index] = await writer.AppendAsync(header, payload, holds, cancellationToken).ConfigureAwait(false);
    }
    return await CommitAsync(key, options?.Conditions, values with { Extents = extents }, sync, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Replaces the current blob if the conditions hold and returns the new record. Without the sync, the caller applies
  /// the WAL sync policy.
  /// </summary>
  internal async Task<BlobRecord> CommitAsync(byte[] key, BlobConditions conditions, BlobRecordValues values, bool sync,
      CancellationToken cancellationToken)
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
    if (sync)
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
