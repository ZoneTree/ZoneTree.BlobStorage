using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobDownloads(BlobStoreCore core, BlobVersions versions) : BlobStorePart(core)
{
  /// <summary>Opens a download of a version of a blob, its current one or an earlier one.</summary>
  /// <exception cref="BlobNotFoundException">The blob has no version with the tag, or the version is a delete marker.</exception>
  internal BlobLayout DownloadVersion(string name, string versionTag, long offset, long length, BlobConditions conditions, Guid lease)
  {
    Core.ThrowIfDeleted();
    return Download(versions.KeyOf(name, versionTag), offset, length, conditions, lease);
  }

  /// <summary>
  /// Opens a download of a range of the blob under a key: the layout of the version it reads now, with the volumes
  /// of its extents and the parts of the version leased under the lease the client names.
  /// </summary>
  /// <exception cref="BlobNotFoundException">No blob is under the key.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The range starts past the blob's end.</exception>
  internal BlobLayout Download(byte[] key, long offset, long length, BlobConditions conditions, Guid lease)
  {
    Core.ThrowIfDeleted();
    var record = Core.Find(key) ?? throw Core.NotFound(key);
    BlobStoreCore.Check(conditions, record, key);
    if (offset < 0 || offset > record.Size)
      throw new ArgumentOutOfRangeException(nameof(offset), offset, $"The range starts past the end of the {BlobKeys.Describe(key)}, at byte {record.Size}.");
    var count = length < 0 ? record.Size - offset : Math.Min(length, record.Size - offset);
    var volumes = record.Extents?.Select(extent => extent.Volume).ToArray() ?? [];
    TakeLease(lease, record.HasPartRecords ? [record.WriteId] : [], volumes);
    Counts.Downloaded(count);
    var bytes = record.IsInline ? record.Bytes.Slice((int)offset, (int)count) : default;
    return new BlobLayout(record.Properties(Name, key), record.WriteId, record.ExtentKeyUnder(key), Options.DownloadLease, offset, count, bytes,
        record.Extents, record.IsAppendBlob ? AppendsOf(record) : record.Parts, volumes)
    {
      Appended = record.IsAppendBlob
    };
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
    var part = BlobPartRecord.Decode(key, value);
    var volumes = part.Extents.Select(extent => extent.Volume).ToArray();
    TakeLease(lease, [writeId], volumes);
    return (part, volumes);
  }

  internal void TakeLease(Guid lease, IEnumerable<Guid> versions, IEnumerable<long> volumes)
  {
    var numbers = volumes.ToArray();
    foreach (var number in numbers)
    {
      if (!Volumes.Contains(number))
        throw new BlobNotFoundException($"Volume {number} of container '{Name}', which a download reads, was deleted.");
    }
    Leases.Take(lease, versions, numbers);
  }

  /// <summary>Ends a reader's lease.</summary>
  internal void ReleaseLease(Guid lease) => Leases.Release(lease);
}
