using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobDownloads(BlobStoreCore core, BlobVersions versions) : BlobStorePart(core)
{
  /// <summary>Opens a download of a version of a blob, its current one or an earlier one.</summary>
  /// <exception cref="BlobNotFoundException">The blob has no version with the tag, or the version is a delete marker.</exception>
  internal BlobLayout DownloadVersion(string name, string versionTag, long offset, long length, BlobConditions conditions, Guid lease, BlobActivity activity = null)
  {
    Core.ThrowIfDeleted();
    return Download(versions.KeyOf(name, versionTag), offset, length, conditions, lease, activity);
  }

  /// <summary>
  /// Opens a download of a range of the blob under a key: the layout of the version it reads now. A small range comes
  /// with its bytes. For a larger one, the volumes of the extents and the parts of the version are leased under the
  /// lease the client names.
  /// </summary>
  /// <exception cref="BlobNotFoundException">No blob is under the key.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The range starts past the blob's end.</exception>
  internal BlobLayout Download(byte[] key, long offset, long length, BlobConditions conditions, Guid lease, BlobActivity activity = null)
  {
    Core.ThrowIfDeleted();
    var record = Core.Find(key) ?? throw Core.NotFound(key);
    BlobStoreCore.Check(conditions, record, key);
    if (offset < 0 || offset > record.Size)
      throw new ArgumentOutOfRangeException(nameof(offset), offset, $"The range starts past the end of the {BlobKeys.Describe(key)}, at byte {record.Size}.");
    var count = length < 0 ? record.Size - offset : Math.Min(length, record.Size - offset);
    var buffer = record.Extents != null && count <= WireBlobs.MaximumReplyBytes ? ReadExtents(record, key, offset, (int)count) : null;
    var extents = buffer == null ? record.Extents : null;
    var volumes = extents?.Select(extent => extent.Volume).ToArray() ?? [];
    if (extents != null || record.HasPartRecords)
      Leases.Take(lease, record.HasPartRecords ? [record.WriteId] : [], volumes, activity: activity);
    Counts.Downloaded(count);
    var bytes = record.IsInline ? record.Bytes.Slice((int)offset, (int)count) : buffer?.Memory ?? default;
    return new BlobLayout(record.Properties(Name, key), record.WriteId, record.ExtentKeyUnder(key), Options.DownloadLease, offset, count, bytes,
        extents, record.IsAppendBlob ? AppendsOf(record) : record.Parts, volumes)
    {
      Appended = record.IsAppendBlob,
      Buffer = buffer
    };
  }

  SharedBuffer ReadExtents(BlobRecord record, byte[] key, long offset, int count)
  {
    var buffer = new SharedBuffer(count);
    if (TryReadExtents(record, key, offset, buffer.Memory.Span))
      return buffer;
    buffer.Dispose();
    return null;
  }

  /// <summary>
  /// Reads a range of a blob from its extents. The volumes are held only for the read, so it needs no lease. Returns
  /// false if an extent cannot be read: the caller then leaves the blob to a leased download, whose reads report why.
  /// </summary>
  bool TryReadExtents(BlobRecord record, byte[] key, long offset, Span<byte> destination)
  {
    var extentKey = record.ExtentKeyUnder(key);
    try
    {
      for (var index = 0; !destination.IsEmpty; ++index)
      {
        var extent = record.Extents[index];
        if (offset >= extent.PayloadLength)
        {
          offset -= extent.PayloadLength;
          continue;
        }
        var count = (int)Math.Min(extent.PayloadLength - offset, destination.Length);
        BlobExtentStream.ReadRange(Core.Blobs.Volumes, Core.Id, extentKey, record.WriteId, index, extent, offset, destination[..count]);
        destination = destination[count..];
        offset = 0;
      }
      return true;
    }
    catch (Exception error) when (error is SocketProtocolException or BlobCorruptionException or IOException or ArgumentException)
    {
      return false;
    }
  }

  /// <summary>
  /// Writes a blob's entry in a batch download's reply: a byte that says what follows, then the blob's properties
  /// without the names the client has, and its bytes. Returns the blob's size, or null for an entry without bytes.
  /// </summary>
  internal long? WriteEntry(WireOutput output, string name)
  {
    var writer = new FormatWriter(output);
    var start = output.Written.Length;
    var key = BlobKeys.OfBlob(name);
    try
    {
      if (Core.Find(key) is not { } record)
      {
        writer.WriteByte(WireBlobs.BatchedMissing);
        return null;
      }
      if (!record.HasPartRecords && record.Size <= WireBlobs.MaximumReplyBytes)
      {
        var size = (int)record.Size;
        writer.WriteByte(WireBlobs.BatchedBytes);
        WireBlobs.WriteProperties(writer, record.Properties(null, null, null));
        writer.WriteVarUInt((ulong)size);
        if (output.Written.Length - start + size <= WireBlobs.MaximumEntryBytes)
        {
          var bytes = output.GetSpan(size)[..size];
          if (record.IsInline)
            record.Bytes.Span.CopyTo(bytes);
          if (record.IsInline || TryReadExtents(record, key, 0, bytes))
          {
            output.Advance(size);
            return size;
          }
        }
      }
    }
    catch (BlobCorruptionException)
    {
      // The blob's own download reports it.
    }
    output.Truncate(start);
    writer.WriteByte(WireBlobs.BatchedSeparately);
    return null;
  }

  /// <summary>The appends an append blob's record counts, as parts, in order.</summary>
  /// <exception cref="BlobCorruptionException">An append the record counts is missing.</exception>
  internal BlobPartSummary[] AppendsOf(BlobRecord record)
  {
    var appends = new BlobPartSummary[record.Appends];
    foreach (var (number, part) in Core.ReadParts(record.WriteId))
    {
      if (number <= record.Appends)
        appends[number - 1] = new BlobPartSummary(number, part.Size, part.Checksum);
    }
    if (appends.Any(append => append.Number == 0))
      throw new BlobCorruptionException($"An append of the blob of container '{Name}' with version {record.VersionTag} is missing.");
    return appends;
  }

  internal (BlobExtentLocation[] Extents, IReadOnlyList<long> Volumes) DownloadPart(Guid lease, Guid writeId, int number)
  {
    var (part, volumes) = PartOf(lease, writeId, number);
    return (part.Extents, volumes);
  }

  /// <summary>A part of a version a reader reads, with the volumes it is in, leased under the reader's lease.</summary>
  /// <exception cref="BlobNotFoundException">The version was deleted.</exception>
  internal (BlobPartRecord Part, long[] Volumes) PartOf(Guid lease, Guid writeId, int number)
  {
    Core.ThrowIfDeleted();
    var key = BlobKeys.OfPart(writeId, number);
    if (!Records.TryGet(key, out var value))
      throw new BlobNotFoundException($"The version of a blob of container '{Name}' that a download reads was deleted.");
    var part = Core.Decode(key, value, BlobPartRecord.Decode);
    var volumes = part.Extents.Select(extent => extent.Volume).ToArray();
    TakeLease(lease, [writeId], volumes);
    return (part, volumes);
  }

  internal void TakeLease(Guid lease, IReadOnlyList<Guid> versions, IReadOnlyList<long> volumes)
      => Leases.Take(lease, versions, volumes);

  /// <summary>Ends a reader's lease.</summary>
  internal void ReleaseLease(Guid lease) => Leases.Release(lease);
}
