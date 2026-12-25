using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Append blobs: an append blob's bytes are its appends, each a part under the blob's write, numbered in order, and its
/// record counts them, with a checksum each append chains on. The first append creates the blob. The appends of one
/// blob take turns, holding the blob's turn while their bytes are written; an append commits its part's record and the
/// blob's in one change, under the blob's lock.
/// </summary>
internal sealed class BlobAppends(BlobStoreCore core) : BlobStorePart(core)
{
  // The turns of the blobs' appends, which hold while an append's bytes are written.
  readonly KeyedGates<string> Turns = new(StringComparer.Ordinal);

  /// <summary>
  /// Begins an append to a blob, which waits for the appends before it: the blob's conditions and size are checked as
  /// it is, and a blob that does not exist is created by the append's commit with the options' content type and metadata.
  /// The container's quota is checked for the bytes the append adds, where they are known, and for the blob it creates.
  /// </summary>
  /// <param name="name">Append blob name.</param>
  /// <param name="options">Metadata and write conditions.</param>
  /// <param name="cancellationToken">Cancels the append request.</param>
  /// <param name="expectedSize">The size the blob has before the append; -1 for any.</param>
  /// <param name="size">The bytes the append adds, where they are known; zero for an append in pieces, whose commit's admission decides.</param>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold, or the blob has another size than the one expected.</exception>
  /// <exception cref="InvalidOperationException">The blob is not an append blob, or holds the most appends one holds.</exception>
  /// <exception cref="BlobQuotaExceededException">The append would take the container past a bound of its quota.</exception>
  internal async Task<BlobAppendWriter> BeginAsync(string name, BlobUploadOptions options, long expectedSize, long size,
      CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    BlobNames.ValidateUpload(options);
    var key = BlobKeys.OfBlob(name);
    var turn = await Turns.EnterAsync(name, cancellationToken).ConfigureAwait(false);
    try
    {
      Core.ThrowIfDeleted();
      var existing = Core.Find(key);
      BlobStoreCore.Check(options?.Conditions, existing, key);
      if (expectedSize >= 0 && (existing?.Size ?? 0) != expectedSize)
        throw new BlobConditionFailedException($"Blob '{name}' has {existing?.Size ?? 0} bytes, not the {expectedSize} the append expects.");
      if (existing is { IsAppendBlob: false })
        throw new InvalidOperationException($"Blob '{name}' is not an append blob: an upload replaces it.");
      if (existing?.Appends >= BlobLimits.MaximumAppends)
        throw new InvalidOperationException($"Blob '{name}' holds the most appends an append blob holds, {BlobLimits.MaximumAppends}.");
      var writeId = existing?.WriteId ?? Guid.NewGuid();
      var number = (existing?.Appends ?? 0) + 1;
      var creation = existing == null ? options ?? new BlobUploadOptions() : null;
      // The quota is checked for the change the append plans, before its bytes are stored; the commit's admission decides.
      Core.ThrowUnlessRoomFor(() => ChangeOf(key, writeId, number, existing, creation, new BlobPartRecord(size, 0, []), DateTime.UtcNow.Ticks)?.Changes);
      return new BlobAppendWriter(this, Core.Writer, name, writeId, number, existing, creation, turn);
    }
    catch
    {
      turn.Dispose();
      throw;
    }
  }

  /// <summary>Appends bytes a request carries to a blob, and returns its properties once the append is durable.</summary>
  internal async Task<BlobProperties> AppendAsync(string name, BlobUploadOptions options, long expectedSize, string checksum, ReadOnlyMemory<byte> content,
      CancellationToken cancellationToken)
  {
    if (content.Length > WireBlobs.MaximumPieceBytes)
      throw new ArgumentException($"An append in one request has at most {WireBlobs.MaximumPieceBytes} bytes.", nameof(content));
    using var append = await BeginAsync(name, options, expectedSize, content.Length, cancellationToken).ConfigureAwait(false);
    await append.AppendAsync(0, content, cancellationToken).ConfigureAwait(false);
    return await append.CommitAsync(content.Length, checksum, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Commits an append whose bytes are durable on disk, as the blob's next append, and returns the blob's
  /// properties once the change is durable; an empty append creates a blob that does not exist, and changes nothing else.
  /// </summary>
  /// <exception cref="BlobConditionFailedException">The blob changed since the append began.</exception>
  /// <exception cref="InvalidOperationException">A volume the append's extents are in was retired.</exception>
  internal async Task<BlobProperties> CommitAsync(BlobAppendWriter append, BlobPartRecord part, CancellationToken cancellationToken)
  {
    var key = append.Key;
    BlobRecord stored;
    using (await Core.LockKeyAsync(key).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var existing = Core.FindReplaced(key, out var exists);
      // An upload or a delete takes no turn of the appends, so the blob may have changed since the append began.
      if (append.Existing == null ? exists : existing?.WriteId != append.WriteId || existing.Appends != append.Number - 1)
        throw new BlobConditionFailedException($"Blob '{append.Name}' changed while the append to it was written.");
      if (ChangeOf(key, append.WriteId, append.Number, existing, append.Creation, part, DateTime.UtcNow.Ticks) is not { } change)
        return existing.Properties(Name, key);
      stored = change.Stored;
      await Core.ApplyAsync(change.Changes).ConfigureAwait(false);
    }
    await Records.SyncWalAsync(cancellationToken).ConfigureAwait(false);
    Counts.Uploaded(part.Size);
    return stored.Properties(Name, key);
  }

  /// <summary>
  /// The change an append makes, and the blob's record after it: its part's record, under the blob's write, and the
  /// blob's record with the append counted, or the blob it creates; null for an empty append to a blob that exists,
  /// which changes nothing. An append plans it so before it stores its bytes, and commits it so.
  /// </summary>
  static (BlobChanges Changes, BlobRecord Stored)? ChangeOf(byte[] key, Guid writeId, int number, BlobRecord existing, BlobUploadOptions creation,
      BlobPartRecord part, long now)
  {
    if (part.Size == 0 && existing != null)
      return null;
    var blob = existing ?? BlobRecord.NewAppendBlob(creation, writeId, now);
    var stored = part.Size == 0 ? blob : blob.WithAppend(part.Size, part.Checksum, now);
    var changes = new BlobChanges();
    if (part.Size > 0)
      changes.Put(BlobKeys.OfPart(writeId, number), part);
    return (changes.Put(key, stored), stored);
  }
}
