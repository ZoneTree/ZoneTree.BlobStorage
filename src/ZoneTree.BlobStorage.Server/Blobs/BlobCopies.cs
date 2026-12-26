using System.Buffers;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobCopies(BlobStoreCore core, BlobVersions versions, BlobWrites writes) : BlobStorePart(core)
{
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
    var sourceKey = store.Versions.KeyOf(sourceName, sourceVersionTag);
    var record = store.Core.Find(sourceKey) ?? throw store.Core.NotFound(sourceKey);
    BlobStoreCore.Check(sourceConditions, record, sourceKey);
    var copied = new BlobUploadOptions
    {
      ContentType = options?.ContentType ?? record.ContentType,
      Metadata = options?.Metadata ?? record.Metadata,
      Conditions = options?.Conditions
    };
    if (record.IsInline)
      return (await writes.StoreAsync(key, copied, WireBlobs.ChecksumText(record.Checksum), record.Bytes, link: null, cancellationToken)
          .ConfigureAwait(false)).Properties(Name, key);

    var lease = Guid.NewGuid();
    var volumes = record.Extents?.Select(extent => extent.Volume).ToArray() ?? [];
    store.Core.Leases.Take(lease, record.HasPartRecords ? [record.WriteId] : [], volumes, owned: true);
    try
    {
      var writeId = Guid.NewGuid();
      var values = new BlobRecordValues(copied, writeId, record.Size, record.Checksum, DateTime.UtcNow.Ticks);
      // The quota is checked before any byte is copied; the admission of the copy's record decides.
      if (Core.HasQuota)
        Core.ThrowUnlessRoomFor(versions.PlanReplacing(key, values));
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
      BlobRecord stored;
      var parts = record.IsAppendBlob ? store.Downloads.AppendsOf(record) : record.Parts;
      try
      {
        foreach (var summary in parts)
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
        values = record.IsAppendBlob ? values with { Appends = record.Appends } : values with { Parts = parts };
        stored = await writes.ReplaceAsync(key, copied.Conditions, values, cancellationToken).ConfigureAwait(false);
      }
      catch
      {
        // The parts copied so far go, as an aborted upload's do.
        Core.QueueOrphan(writeId);
        throw;
      }
      // From here on the parts are the blob's, even if the sync that acknowledges it fails.
      return (await writes.AcknowledgeAsync(stored).ConfigureAwait(false)).Properties(Name, key);
    }
    finally
    {
      store.Downloads.ReleaseLease(lease);
    }
  }

  async Task<BlobExtentLocation> CopyExtentAsync(long sourceContainer, BlobExtentLocation location,
      Guid sourceWriteId, int sourceIndex, byte[] key, Guid writeId, int index, BlobVolumeHolds holds, CancellationToken cancellationToken)
  {
    var length = location.HeaderLength + checked((int)location.PayloadLength);
    var buffer = ArrayPool<byte>.Shared.Rent(length);
    try
    {
      var extent = buffer.AsMemory(0, length);
      if (await Blobs.Volumes.ReadAsync(sourceContainer, location.Volume, location.Offset, extent, cancellationToken).ConfigureAwait(false) != length ||
          !IsWhole(extent.Span, location, sourceWriteId, sourceIndex))
        throw new BlobCorruptionException($"Invalid source extent in volume {location.Volume}.");
      var payload = extent[location.HeaderLength..];
      var header = BlobExtentFormat.CreateHeader(key, writeId, index, payload.Span);
      return await Core.Writer.AppendAsync(header, payload, holds, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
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
