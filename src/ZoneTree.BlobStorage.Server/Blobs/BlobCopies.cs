using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed record BlobCopySource(byte[] Record, byte[] Key, IReadOnlyList<BlobPartSummary> Parts, long[] Volumes);

internal sealed class BlobCopies(BlobStoreCore core, BlobVersions versions, BlobDownloads downloads, BlobWrites writes) : BlobStorePart(core)
{
  /// <summary>Opens a version of a blob for a copy, its current one or an earlier one, under a lease on what it reads.</summary>
  /// <exception cref="BlobNotFoundException">No blob has the name, or no version the tag, or the version is a delete marker.</exception>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  internal BlobCopySource OpenSource(string name, string versionTag, BlobConditions conditions, Guid lease)
  {
    Core.ThrowIfDeleted();
    var key = versions.KeyOf(name, versionTag);
    var record = Core.Find(key) ?? throw Core.NotFound(key);
    BlobStoreCore.Check(conditions, record, key);
    var volumes = record.Extents?.Select(extent => extent.Volume).ToArray() ?? [];
    downloads.TakeLease(lease, record.HasPartRecords ? [record.WriteId] : [], volumes);
    return new BlobCopySource(record.Encode(), key, record.IsAppendBlob ? downloads.AppendsOf(record) : record.Parts, volumes);
  }
  internal async Task<BlobProperties> CopyAsync(BlobSession session, string sourceContainerName, string sourceName, string sourceVersionTag,
      BlobConditions sourceConditions, string name, BlobUploadOptions options, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    BlobNames.ValidateUpload(options);
    var key = BlobKeys.OfBlob(name);
    // The destination's conditions are checked before any byte is copied, and again when the copy's record is written.
    BlobStoreCore.Check(options?.Conditions, Core.FindReplaced(key, out _), key);
    var sourceContainer = sourceContainerName == null ? Blobs.Lookup(Id) : Blobs.Lookup(sourceContainerName);
    session.Demand(sourceContainer.Item, BlobPermissions.Read);
    var store = sourceContainer.Store;
    using var sourceLease = store.Acquire();
    var lease = Guid.NewGuid();
    var source = store.Copies.OpenSource(sourceName, sourceVersionTag, sourceConditions, lease);
    using var renewing = new CancellationTokenSource();
    var record = BlobRecord.Decode(source.Key, source.Record);
    var renewal = RenewLeaseAsync(store, lease, record, source, renewing.Token);
    try
    {
      var copied = new BlobUploadOptions
      {
        ContentType = options?.ContentType ?? record.ContentType,
        Metadata = options?.Metadata ?? record.Metadata,
        Conditions = options?.Conditions
      };
      if (record.IsInline)
        return (await writes.StoreAsync(key, copied, WireBlobs.ChecksumText(record.Checksum), record.Bytes, link: null, cancellationToken)
            .ConfigureAwait(false)).Properties(Name, key);
      var writeId = Guid.NewGuid();
      var values = new BlobRecordValues(copied, writeId, record.Size, record.Checksum, DateTime.UtcNow.Ticks);
      // The quota is checked before any byte is copied; the admission of the copy's record decides.
      Core.ThrowUnlessRoomFor(() => versions.PlanReplacing(key, values));
      using var holds = new BlobVolumeHolds();
      if (record.Extents != null)
      {
        var extents = new BlobExtentLocation[record.Extents.Length];
        for (var index = 0; index < extents.Length; ++index)
          extents[index] = await CopyExtentAsync(store.Id, record.Extents[index], record.WriteId, index, key, writeId, index,
              holds, cancellationToken).ConfigureAwait(false);
        return (await writes.CommitAsync(key, copied.Conditions, values with { Extents = extents }, cancellationToken).ConfigureAwait(false))
            .Properties(Name, key);
      }
      try
      {
        foreach (var summary in source.Parts)
        {
          var (part, _) = store.Downloads.PartOf(lease, record.WriteId, summary.Number);
          var extents = new BlobExtentLocation[part.Extents.Length];
          for (var index = 0; index < extents.Length; ++index)
          {
            var partIndex = BlobExtentFormat.PartIndex(summary.Number, index);
            extents[index] = await CopyExtentAsync(store.Id, part.Extents[index], record.WriteId, partIndex, key, writeId, partIndex,
                holds, cancellationToken).ConfigureAwait(false);
          }
          Core.Apply(new BlobChanges().Put(BlobKeys.OfPart(writeId, summary.Number), part with { Extents = extents }));
        }
        values = record.IsAppendBlob ? values with { Appends = record.Appends } : values with { Parts = [.. source.Parts] };
        return (await writes.CommitAsync(key, copied.Conditions, values, cancellationToken).ConfigureAwait(false)).Properties(Name, key);
      }
      catch
      {
        // The parts copied so far go, as an aborted upload's do.
        Core.QueueOrphan(writeId);
        throw;
      }
    }
    finally
    {
      await renewing.CancelAsync().ConfigureAwait(false);
      await renewal.ConfigureAwait(false);
      store.Downloads.ReleaseLease(lease);
    }
  }

  /// <summary>Renews a copy's lease on its source four times as often as it runs out, until the copy ends.</summary>
  async Task RenewLeaseAsync(BlobContainerStore store, Guid lease, BlobRecord record, BlobCopySource source, CancellationToken cancellationToken)
  {
    try
    {
      while (true)
      {
        await Task.Delay(Options.DownloadLease / 4, cancellationToken).ConfigureAwait(false);
        store.Downloads.TakeLease(lease, record.HasPartRecords ? [record.WriteId] : [], source.Volumes);
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
  }

  async Task<BlobExtentLocation> CopyExtentAsync(long sourceContainer, BlobExtentLocation location,
      Guid sourceWriteId, int sourceIndex, byte[] key, Guid writeId, int index, BlobVolumeHolds holds, CancellationToken cancellationToken)
  {
    var extent = new byte[location.HeaderLength + checked((int)location.PayloadLength)];
    if (await Blobs.Volumes.ReadAsync(sourceContainer, location.Volume, location.Offset, extent, cancellationToken).ConfigureAwait(false) != extent.Length ||
        !IsWhole(extent, location, sourceWriteId, sourceIndex))
      throw new BlobCorruptionException($"Invalid source extent in volume {location.Volume}.");
    var payload = extent.AsMemory(location.HeaderLength);
    var header = BlobExtentFormat.CreateHeader(key, writeId, index, payload.Span);
    return await Core.Writer.AppendAsync(header, payload, holds, cancellationToken).ConfigureAwait(false);
  }

  static bool IsWhole(ReadOnlySpan<byte> extent, BlobExtentLocation location, Guid writeId, int index)
  {
    if (extent.Length != location.HeaderLength + location.PayloadLength || !BlobExtentFormat.TryRead(extent, out var header) ||
        header.WriteId != writeId || header.Index != index || header.PayloadLength != location.PayloadLength || header.Length != location.HeaderLength)
      return false;
    for (var block = 0; block < BlobExtentFormat.Blocks(header.PayloadLength); ++block)
    {
      var start = header.Length + block * BlobExtentFormat.BlockSize;
      if (!BlobExtentFormat.BlockMatches(extent, header, block, extent.Slice(start, Math.Min(BlobExtentFormat.BlockSize, extent.Length - start))))
        return false;
    }
    return true;
  }
}
