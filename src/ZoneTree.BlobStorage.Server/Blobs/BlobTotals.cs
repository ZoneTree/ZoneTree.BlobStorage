using System.Buffers;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// What the records of a container add up to: its usage, the live bytes of its volumes, the bytes of the parts of
/// uploads that have not ended, the parts no record keeps, and the keys of the damaged records whose bytes it leaves out.
/// A clean shutdown saves it, so the next start need not read every record. Compaction deletes volumes by it, so a
/// start that cannot trust it counts the records instead.
/// </summary>
internal sealed record BlobTotals(BlobTotals.Usage Used, BlobTotals.VolumeUse[] Volumes, (Guid WriteId, long Bytes)[] Uploads, Guid[] Orphans,
    byte[][] Damaged)
{
  const byte Format = 1;

  internal readonly record struct Usage(long Blobs, long Bytes, long Versions, long VersionBytes, long InlineBytes)
  {
    /// <summary>The usage with a version under a key counted in.</summary>
    internal Usage With(ReadOnlySpan<byte> key, BlobRecord record)
    {
      var counted = this with { InlineBytes = InlineBytes + (record.IsInline ? record.Bytes.Length : 0) };
      return BlobKeys.KindOf(key) == BlobKeys.Version
          ? counted with { Versions = Versions + 1, VersionBytes = VersionBytes + record.Size }
          : counted with { Blobs = Blobs + 1, Bytes = Bytes + record.Size };
    }
  }

  /// <summary>The bytes of a volume that records use, and where the last of them ends.</summary>
  internal readonly record struct VolumeUse(long Number, long Live, long Reached);

  /// <summary>
  /// Counts the records of a container. A damaged one counts as a blob or a version of no bytes, and may own any bytes
  /// and parts that no other record does.
  /// </summary>
  internal static BlobTotals Count(BlobRecords records)
  {
    var used = new Usage();
    var volumes = new Dictionary<long, (long Live, long Reached)>();
    var multipart = new HashSet<Guid>();
    var pending = new HashSet<Guid>();
    // The bytes of the parts under each write, which count toward the quota for an upload that has not ended.
    var parts = new Dictionary<Guid, long>();
    var damaged = new List<byte[]>();
    using var iterator = records.CreateIterator();
    while (iterator.Next())
    {
      var key = iterator.CurrentKey;
      try
      {
        switch (BlobKeys.KindOf(key))
        {
          case BlobKeys.Blob:
          case BlobKeys.Version:
          case BlobKeys.Stage:
            var record = BlobRecord.Decode(key, iterator.CurrentValue);
            used = used.With(key, record);
            if (record.HasPartRecords)
              multipart.Add(record.WriteId);
            else if (record.Extents != null)
              Use(record.Extents);
            break;
          case BlobKeys.Part:
            var part = BlobPartRecord.Decode(key, iterator.CurrentValue);
            Use(part.Extents);
            var writeId = BlobKeys.ParsePart(key).WriteId;
            parts[writeId] = parts.GetValueOrDefault(writeId) + part.Size;
            break;
          case BlobKeys.Upload:
            pending.Add(BlobKeys.ParseUpload(key));
            break;
        }
      }
      catch (BlobCorruptionException)
      {
        damaged.Add(key.ToArray());
        if (BlobKeys.KindOf(key) == BlobKeys.Part)
          parts.TryAdd(BlobKeys.ParsePart(key).WriteId, 0);
        else
          used = used.With(key, BlobRecord.Unreadable);
      }
    }
    return new BlobTotals(used,
        volumes.Select(volume => new VolumeUse(volume.Key, volume.Value.Live, volume.Value.Reached)).ToArray(),
        parts.Where(part => pending.Contains(part.Key)).Select(part => (part.Key, part.Value)).ToArray(),
        parts.Keys.Where(writeId => !multipart.Contains(writeId) && !pending.Contains(writeId)).ToArray(),
        [.. damaged]);

    void Use(IEnumerable<BlobExtentLocation> extents)
    {
      foreach (var extent in extents)
      {
        var (live, reached) = volumes.GetValueOrDefault(extent.Volume);
        volumes[extent.Volume] = (live + extent.StoredLength, Math.Max(reached, extent.Offset + extent.StoredLength));
      }
    }
  }

  internal byte[] Encode()
  {
    var output = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, this, static (writer, totals) =>
    {
      writer.WriteByte(Format);
      writer.WriteLong(totals.Used.Blobs);
      writer.WriteLong(totals.Used.Bytes);
      writer.WriteLong(totals.Used.Versions);
      writer.WriteLong(totals.Used.VersionBytes);
      writer.WriteLong(totals.Used.InlineBytes);
      writer.WriteVarUInt((ulong)totals.Volumes.Length);
      foreach (var volume in totals.Volumes)
      {
        writer.WriteLong(volume.Number);
        writer.WriteLong(volume.Live);
        writer.WriteLong(volume.Reached);
      }
      writer.WriteVarUInt((ulong)totals.Uploads.Length);
      foreach (var (writeId, bytes) in totals.Uploads)
      {
        writer.WriteGuid(writeId);
        writer.WriteLong(bytes);
      }
      writer.WriteGuids(totals.Orphans);
      writer.WriteVarUInt((ulong)totals.Damaged.Length);
      foreach (var key in totals.Damaged)
        writer.WriteBytes(key);
    });
    return output.WrittenSpan.ToArray();
  }

  /// <summary>Reads saved totals; null for bytes that are damaged or in another format.</summary>
  internal static BlobTotals Decode(byte[] bytes)
  {
    var position = 0;
    if (!CheckedRecords.TryRead(bytes, ref position, out var payload) || position != bytes.Length)
      return null;
    var reader = new FormatReader(payload);
    try
    {
      if (reader.ReadByte() != Format)
        return null;
      var used = new Usage(reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong());
      var volumes = new VolumeUse[reader.ReadCount()];
      for (var i = 0; i < volumes.Length; ++i)
        volumes[i] = new(reader.ReadLong(), reader.ReadLong(), reader.ReadLong());
      var uploads = new (Guid, long)[reader.ReadCount()];
      for (var i = 0; i < uploads.Length; ++i)
        uploads[i] = (reader.ReadGuid(), reader.ReadLong());
      var orphans = reader.ReadGuids();
      var damaged = new byte[reader.ReadCount()][];
      for (var i = 0; i < damaged.Length; ++i)
        damaged[i] = reader.ReadBytes().ToArray();
      reader.EnsureEnd();
      return new BlobTotals(used, volumes, uploads, orphans, damaged);
    }
    catch (InvalidDataException)
    {
      return null;
    }
  }
}
