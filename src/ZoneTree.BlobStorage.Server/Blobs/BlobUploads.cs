using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobUploads(BlobStoreCore core, BlobVersions versions) : BlobStorePart(core)
{
  /// <summary>
  /// Begins an upload in parts of a blob, or of a staged blob for a null name, if its conditions hold for the blob as
  /// it is and the container's quota leaves room for its first byte and its blob, and returns its id and when it began.
  /// Its parts count toward the quota as they are recorded, until it completes or is aborted.
  /// </summary>
  /// <exception cref="BlobQuotaExceededException">The container holds as much as its quota allows.</exception>
  internal async Task<(Guid WriteId, long StartedTicks)> BeginAsync(string name, BlobUploadOptions options, bool ephemeral,
      CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable();
    var writeId = Guid.NewGuid();
    if (name == null)
      BlobNames.ValidateStage(options);
    else
    {
      BlobNames.ValidateBlob(name);
      BlobNames.ValidateUpload(options);
      BlobStoreCore.Check(options?.Conditions, Core.FindReplaced(BlobKeys.OfBlob(name), out _), BlobKeys.OfBlob(name));
    }
    // A container as full as its quota allows begins no upload: a blob of one byte in place of the target must fit.
    var target = name == null ? BlobKeys.OfStage(writeId) : BlobKeys.OfBlob(name);
    if (Core.HasQuota)
      Core.ThrowUnlessRoomFor(versions.PlanReplacing(target, new BlobRecordValues(options, writeId, 1, 0, DateTime.UtcNow.Ticks)));
    var now = DateTime.UtcNow.Ticks;
    var record = new BlobUploadRecord(name, options ?? new BlobUploadOptions(), now, ephemeral, now);
    Core.Apply(new BlobChanges().Put(BlobKeys.OfUpload(writeId), record.Encode()));
    await SyncIfFullAsync().ConfigureAwait(false);
    return (writeId, record.StartedTicks);
  }

  /// <summary>An upload in parts that has neither completed nor been aborted.</summary>
  /// <exception cref="BlobUploadNotFoundException">No upload has the id.</exception>
  internal BlobUploadRecord Find(Guid writeId)
  {
    Core.ThrowIfDeleted();
    var key = BlobKeys.OfUpload(writeId);
    return Records.TryGet(key, out var value)
        ? Core.Decode(key, value, BlobUploadRecord.Decode)
        : throw NotFound(writeId);
  }

  /// <summary>
  /// What an upload to resume holds. One whose record cannot be read comes back without a name, so its owner can abort
  /// it, which is all it still takes.
  /// </summary>
  /// <exception cref="BlobUploadNotFoundException">No upload has the id.</exception>
  internal BlobUploadRecord Resume(Guid writeId)
  {
    Core.ThrowIfDeleted();
    var key = BlobKeys.OfUpload(writeId);
    return Records.TryGet(key, out var value)
        ? Core.TryDecode(key, value, BlobUploadRecord.Decode) ?? Damaged
        : throw NotFound(writeId);
  }

  // Stands for an upload whose record cannot be read.
  static readonly BlobUploadRecord Damaged = new(null, new BlobUploadOptions(), 0, false, 0);

  BlobUploadNotFoundException NotFound(Guid writeId)
      => new($"Container '{Name}' has no upload '{BlobKeys.UploadId(writeId)}': it completed, was aborted, or never began.");

  /// <summary>The parts an upload holds so far, without those whose records cannot be read, which its owner uploads again.</summary>
  /// <exception cref="BlobUploadNotFoundException">No upload has the id.</exception>
  internal IReadOnlyList<BlobPart> Parts(Guid writeId)
  {
    Find(writeId);
    return Core.FindParts(writeId).Where(entry => entry.Part != null).Select(entry => entry.Part.Part(entry.Number)).ToArray();
  }

  /// <summary>
  /// Records a written part in place of any previous part with the same number.
  /// The part counts toward the container's quota until the upload ends.
  /// </summary>
  /// <param name="writeId">Identifier of the upload.</param>
  /// <param name="target">The key of the blob the upload creates, which the part's extents name.</param>
  /// <param name="number">Part number.</param>
  /// <param name="part">Metadata for the written part.</param>
  /// <param name="cancellationToken">Cancels the operation.</param>
  /// <exception cref="BlobUploadNotFoundException">No upload has the id.</exception>
  /// <exception cref="ArgumentException">The upload creates another blob.</exception>
  /// <exception cref="InvalidOperationException">A volume the part's extents are in was retired.</exception>
  /// <exception cref="BlobQuotaExceededException">The part would take the container past its bound on bytes.</exception>
  internal async Task RecordPartAsync(Guid writeId, byte[] target, int number, BlobPartRecord part, CancellationToken cancellationToken)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(number, 1, nameof(number));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(number, BlobLimits.MaximumParts, nameof(number));
    using (await Records.LockAsync(BlobKeys.OfUpload(writeId), cancellationToken).ConfigureAwait(false))
    {
      var upload = Find(writeId);
      if (!upload.TargetOf(writeId).AsSpan().SequenceEqual(target))
        throw new ArgumentException($"Upload '{BlobKeys.UploadId(writeId)}' creates another blob.", nameof(target));
      var changes = new BlobChanges().Put(BlobKeys.OfPart(writeId, number), part);
      var now = DateTime.UtcNow.Ticks;
      if (upload.NeedsRenewal(now))
        changes.Put(BlobKeys.OfUpload(writeId), (upload with { ActiveTicks = now }).Encode());
      Core.Apply(changes);
    }
    await SyncIfFullAsync().ConfigureAwait(false);
  }

  /// <summary>
  /// Completes an upload: its blob is replaced at once by a version made of the parts named, in order, if the upload's
  /// conditions hold for the blob as it is, or a blob is staged under the upload's id; the parts not named go. Returns
  /// the blob's record and its key. Metadata that are not null replace those the upload began with.
  /// </summary>
  /// <exception cref="BlobUploadNotFoundException">No upload has the id.</exception>
  /// <exception cref="ArgumentException">The numbers are not ascending, or name a part the upload does not hold.</exception>
  internal async Task<(BlobRecord Record, byte[] Key)> CompleteAsync(Guid writeId, IReadOnlyList<int> numbers,
      IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
  {
    BlobNames.ValidateUpload(new BlobUploadOptions { Metadata = metadata });
    var upload = Find(writeId);
    var target = upload.TargetOf(writeId);
    BlobRecord stored;
    using (await Records.LockManyAsync(target, BlobKeys.OfUpload(writeId), cancellationToken).ConfigureAwait(false))
    {
      Find(writeId);
      var existing = Core.FindReplaced(target, out _);
      BlobStoreCore.Check(upload.Options.Conditions, existing, target);
      var parts = Core.ReadParts(writeId);
      var chosen = numbers ?? parts.Keys.ToArray();
      if (chosen.Count == 0)
        throw new ArgumentException($"Upload '{BlobKeys.UploadId(writeId)}' holds no part to complete with.", nameof(numbers));
      for (var index = 0; index < chosen.Count; ++index)
      {
        if (!parts.ContainsKey(chosen[index]))
          throw new ArgumentException($"Upload '{BlobKeys.UploadId(writeId)}' holds no part {chosen[index]}.", nameof(numbers));
        if (index > 0 && chosen[index] <= chosen[index - 1])
          throw new ArgumentException("The parts of a blob are named in ascending order, each once.", nameof(numbers));
      }
      var summaries = chosen.Select(number => new BlobPartSummary(number, parts[number].Size, parts[number].Checksum)).ToArray();
      var now = DateTime.UtcNow.Ticks;
      var options = metadata == null ? upload.Options
          : new BlobUploadOptions { ContentType = upload.Options.ContentType, Metadata = metadata, Conditions = upload.Options.Conditions };
      stored = new BlobRecordValues(options, writeId, summaries.Sum(part => part.Size),
          WireBlobs.PartsChecksum(summaries.Select(part => part.Checksum)), now)
      {
        Parts = summaries,
        Link = upload.Stages ? BlobStages.NewLink(Options, now) : null
      }.Build(existing);
      var changes = versions.Replace(new BlobChanges(), target, existing, stored, now).Delete(BlobKeys.OfUpload(writeId));
      var kept = chosen.ToHashSet();
      foreach (var number in parts.Keys.Where(number => !kept.Contains(number)))
        changes.Delete(BlobKeys.OfPart(writeId, number));
      Core.Apply(changes);
    }
    await SyncIfFullAsync().ConfigureAwait(false);
    Counts.Uploaded(stored.Size);
    return (stored, target);
  }

  /// <summary>Aborts an upload: its record goes now, its parts once no download reads them; nothing if no upload has the id.</summary>
  internal async Task AbortAsync(Guid writeId, CancellationToken cancellationToken)
  {
    var key = BlobKeys.OfUpload(writeId);
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      if (!Records.TryGet(key, out _))
        return;
      End(writeId, key);
    }
    await SyncIfFullAsync().ConfigureAwait(false);
  }

  // Under the upload's lock.
  void End(Guid writeId, byte[] key)
  {
    Core.Apply(new BlobChanges().Delete(key));
    Core.QueueOrphan(writeId);
  }

  /// <summary>
  /// Aborts the uploads that stored no part for as long as the container's retention lets them. Those whose records
  /// cannot be read stay for their owners to abort.
  /// </summary>
  internal async Task ExpireAsync(long now, CancellationToken cancellationToken)
  {
    if (Core.Settings.Retention?.MaximumUploadIdleTime is not { } limit)
      return;
    var idle = new List<byte[]>();
    using (var iterator = Records.CreateIterator())
    {
      iterator.Seek(BlobKeys.EveryUpload.Lower);
      while (iterator.Next() && BlobKeys.EveryUpload.Contains(iterator.CurrentKey))
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (Core.TryDecode(iterator.CurrentKey, iterator.CurrentValue, BlobUploadRecord.Decode)?.IsIdle(limit, now) == true)
          idle.Add(iterator.CurrentKey.ToArray());
      }
    }
    foreach (var key in idle)
    {
      using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
      {
        Core.ThrowIfDeleted();
        // A part may have come since, or the rule gone.
        if (Core.Settings.Retention?.MaximumUploadIdleTime is { } current && Records.TryGet(key, out var value) &&
            Core.TryDecode(key, value, BlobUploadRecord.Decode)?.IsIdle(current, now) == true)
        {
          End(BlobKeys.ParseUpload(key), key);
          Interlocked.Increment(ref Blobs.Work.ExpiredUploads);
        }
      }
    }
  }

  internal async Task DiscardEndedAsync(Guid writeId)
  {
    try
    {
      await AbortAsync(writeId, default).ConfigureAwait(false);
    }
    catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException
        or BlobContainerNotFoundException)
    {
      Blobs.Logger.LogWarning($"Could not discard an upload of container '{Name}' whose connection ended: {error.Message}");
    }
  }

  /// <summary>
  /// A page of the uploads in parts of blobs whose names start with a prefix, in the order of their ids. Uploads that
  /// stage a blob have no name, nor do those whose records cannot be read, and are listed only without a prefix.
  /// </summary>
  internal (IReadOnlyList<BlobUploadItem> Items, string Token) List(string prefix, string token)
  {
    Core.ThrowIfDeleted();
    var items = new List<BlobUploadItem>();
    string next = null;
    // A page resumes at the upload the one before stopped at, its id the token.
    var start = BlobKeys.EveryUpload.Lower;
    if (token != null)
      start = BlobKeys.TryParseUpload(token, out var resumed)
          ? BlobKeys.OfUpload(resumed)
          : throw new ArgumentException("The continuation token is not one a listing of uploads gave.", nameof(token));
    using (var iterator = Records.CreateIterator())
    {
      iterator.Seek(start);
      while (iterator.Next())
      {
        var key = iterator.CurrentKey;
        if (!BlobKeys.EveryUpload.Contains(key))
          break;
        var id = BlobKeys.UploadId(BlobKeys.ParseUpload(key));
        if (items.Count == WireBlobs.UploadPageSize)
        {
          next = id;
          break;
        }
        var upload = Core.TryDecode(key, iterator.CurrentValue, BlobUploadRecord.Decode) ?? Damaged;
        if (prefix == null || upload.Name?.StartsWith(prefix, StringComparison.Ordinal) == true)
          items.Add(new BlobUploadItem(id, upload.Name, new DateTimeOffset(upload.StartedTicks, TimeSpan.Zero)));
      }
    }
    return (items, next);
  }

  /// <summary>
  /// Deletes the parts of versions that no upload or blob keeps, once no download reads them, a part at a time. The
  /// parts of a version a download pinned wait, as do all of them while the downloads that began with an earlier holder
  /// of the records may still take their leases again.
  /// </summary>
  internal async Task DeleteOrphansAsync(CancellationToken cancellationToken)
  {
    if (Environment.TickCount64 - Core.OpenedTicks < Options.DownloadLease.TotalMilliseconds)
      return;
    foreach (var writeId in Core.Orphans.ToArray())
    {
      if (Core.IsDeleted)
        return;
      using (await Records.LockAsync(BlobKeys.OfUpload(writeId), cancellationToken).ConfigureAwait(false))
      {
        using var removal = Leases.TryRemoveVersion(writeId);
        if (removal == null)
          continue;
        // An upload under the id began again: its parts are not orphans.
        if (!Records.TryGet(BlobKeys.OfUpload(writeId), out _))
        {
          foreach (var (number, _) in Core.FindParts(writeId))
            Core.Apply(new BlobChanges().Delete(BlobKeys.OfPart(writeId, number)));
        }
      }
      Core.ForgetOrphan(writeId);
    }
  }
}
