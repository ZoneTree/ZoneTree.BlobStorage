using System.Buffers.Binary;

namespace ZoneTree.BlobStorage.Protocol;

/// <summary>Where an extent of a blob's bytes is: its volume, where its header starts, and its lengths.</summary>
internal readonly record struct BlobExtentLocation(long Volume, long Offset, int HeaderLength, long PayloadLength)
{
  /// <summary>Every extent starts at a multiple of this many bytes.</summary>
  internal const int Alignment = 8;

  /// <summary>The bytes the extent takes in its volume, up to where the next one may start.</summary>
  internal long StoredLength => (HeaderLength + PayloadLength + Alignment - 1) & ~(long)(Alignment - 1);

  /// <summary>Where the extent's bytes of the blob start in its volume.</summary>
  internal long PayloadOffset => Offset + HeaderLength;
}

/// <summary>A part of a blob made of parts, as its record and a download's layout hold it.</summary>
internal readonly record struct BlobPartSummary(int Number, long Size, ulong Checksum);

internal sealed record BlobLayout(
    BlobProperties Properties, Guid WriteId, byte[] ExtentKey, TimeSpan Lease, long Offset, long Length, ReadOnlyMemory<byte> Bytes,
    IReadOnlyList<BlobExtentLocation> Extents, IReadOnlyList<BlobPartSummary> Parts, IReadOnlyList<long> Volumes)
{
  /// <summary>The pooled buffer that holds <see cref="Bytes"/>, which whoever ends with the layout disposes; null for none.</summary>
  internal SharedBuffer Buffer { get; set; }

  /// <summary>Whether the layout carries the bytes of its range, so reading them takes no other request and no lease.</summary>
  internal bool HoldsBytes => Extents == null && Parts == null;

  /// <summary>Whether the parts are an append blob's appends, whose checksums chain into the blob's.</summary>
  internal bool Appended { get; init; }

  /// <summary>The checksum the parts' checksums make, as the blob's properties carry it.</summary>
  internal string PartsChecksumText => WireBlobs.ChecksumText(
      Appended ? WireBlobs.AppendsChecksum(Parts.Select(part => part.Checksum)) : WireBlobs.PartsChecksum(Parts.Select(part => part.Checksum)),
      Parts.Count);
}

/// <summary>The layouts of blobs on the wire, as <see cref="WireBlobs"/> describes them.</summary>
internal static class WireBlobLayouts
{
  const byte WithBytes = 0;
  const byte WithExtents = 1;
  const byte WithParts = 2;
  const byte WithAppends = 3;

  /// <summary>
  /// A part's extents carry their part's number above this many bits of the extent's place in the part, as an unsigned
  /// 32-bit index, so a part's number goes up to 65535.
  /// </summary>
  internal const int PartShift = 16;

  /// <summary>The index an extent of a part carries: its part's number and its place in the part.</summary>
  internal static int PartIndex(int part, int extent) => unchecked((int)(((uint)part << PartShift) | (uint)extent));

  /// <summary>Whether an extent's index is of a part's extent, rather than of a blob in one request.</summary>
  internal static bool IsPartIndex(int index) => (uint)index >> PartShift != 0;

  /// <summary>The part's number and the extent's place in it, of a part's extent.</summary>
  internal static (int Part, int Extent) SplitPartIndex(int index)
      => ((int)((uint)index >> PartShift), (int)((uint)index & ((1u << PartShift) - 1)));

  internal static void WriteExtent(FormatWriter writer, BlobExtentLocation extent)
  {
    writer.WriteLong(extent.Volume);
    writer.WriteLong(extent.Offset);
    writer.WriteVarUInt((ulong)extent.HeaderLength);
    writer.WriteLong(extent.PayloadLength);
  }

  internal static BlobExtentLocation ReadExtent(ref FormatReader reader)
      => new(reader.ReadLong(), reader.ReadLong(), reader.ReadInt(), reader.ReadLong());

  /// <summary>The bytes of a blob its extents hold.</summary>
  /// <exception cref="OverflowException">The lengths are more than a long holds.</exception>
  internal static long PayloadBytes(BlobExtentLocation[] extents)
  {
    var bytes = 0L;
    foreach (var extent in extents)
      bytes = checked(bytes + extent.PayloadLength);
    return bytes;
  }

  /// <summary>The bytes of a blob its parts hold.</summary>
  /// <exception cref="OverflowException">The sizes are more than a long holds.</exception>
  internal static long PayloadBytes(BlobPartSummary[] parts)
  {
    var bytes = 0L;
    foreach (var part in parts)
      bytes = checked(bytes + part.Size);
    return bytes;
  }

  internal static void WriteExtents(FormatWriter writer, IReadOnlyList<BlobExtentLocation> extents)
  {
    writer.WriteVarUInt((ulong)extents.Count);
    for (var i = 0; i < extents.Count; ++i)
      WriteExtent(writer, extents[i]);
  }

  /// <summary>The most bytes extents take: their count, then each its volume, offset, header length and payload length.</summary>
  internal static long MostBytes(IReadOnlyList<BlobExtentLocation> extents)
      => FormatBytes.MostVarIntBytes + (long)extents.Count * (3 * FormatBytes.MostLongBytes + FormatBytes.MostVarIntBytes);

  /// <summary>The most bytes part summaries take: their count, then each its number, size and checksum.</summary>
  internal static long MostBytes(IReadOnlyList<BlobPartSummary> parts)
      => FormatBytes.MostVarIntBytes + (long)parts.Count * (FormatBytes.MostVarIntBytes + FormatBytes.MostLongBytes + sizeof(ulong));

  internal static BlobExtentLocation[] ReadExtents(ref FormatReader reader)
  {
    var extents = new BlobExtentLocation[reader.ReadCount()];
    for (var index = 0; index < extents.Length; ++index)
      extents[index] = ReadExtent(ref reader);
    return extents;
  }

  internal static void WritePartSummaries(FormatWriter writer, IReadOnlyList<BlobPartSummary> parts)
  {
    writer.WriteVarUInt((ulong)parts.Count);
    Span<byte> checksum = stackalloc byte[sizeof(ulong)];
    for (var i = 0; i < parts.Count; ++i)
    {
      var part = parts[i];
      writer.WriteVarUInt((ulong)part.Number);
      writer.WriteLong(part.Size);
      BinaryPrimitives.WriteUInt64LittleEndian(checksum, part.Checksum);
      writer.WriteRaw(checksum);
    }
  }

  internal static BlobPartSummary[] ReadPartSummaries(ref FormatReader reader)
  {
    var parts = new BlobPartSummary[reader.ReadCount()];
    for (var index = 0; index < parts.Length; ++index)
      parts[index] = new BlobPartSummary(reader.ReadInt(), reader.ReadLong(), ReadChecksum(ref reader));
    return parts;
  }

  /// <summary>Reads a checksum written as eight little-endian bytes.</summary>
  internal static ulong ReadChecksum(ref FormatReader reader)
  {
    var checksum = 0UL;
    for (var index = 0; index < sizeof(ulong); ++index)
      checksum |= (ulong)reader.ReadByte() << (8 * index);
    return checksum;
  }

  internal static void WriteLayout(FormatWriter writer, BlobLayout layout)
  {
    WireBlobs.WriteProperties(writer, layout.Properties);
    writer.WriteGuid(layout.WriteId);
    writer.WriteBytes(layout.ExtentKey);
    writer.WriteLong(layout.Lease.Ticks);
    writer.WriteLong(layout.Offset);
    writer.WriteLong(layout.Length);
    if (layout.Parts != null)
    {
      writer.WriteByte(layout.Appended ? WithAppends : WithParts);
      WritePartSummaries(writer, layout.Parts);
    }
    else if (layout.Extents != null)
    {
      writer.WriteByte(WithExtents);
      WriteExtents(writer, layout.Extents);
    }
    else
    {
      writer.WriteByte(WithBytes);
      writer.WriteBytes(layout.Bytes.Span);
    }
    writer.WriteLongs(layout.Volumes);
  }

  internal static BlobLayout ReadLayout(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var properties = WireBlobs.ReadProperties(ref reader);
    var writeId = reader.ReadGuid();
    var extentKey = reader.ReadBytes() is { IsEmpty: false } key ? key.ToArray() : throw new InvalidDataException("The layout of a download names no key for its extents.");
    var lease = TimeSpan.FromTicks(reader.ReadLong());
    var offset = reader.ReadLong();
    var length = reader.ReadLong();
    ReadOnlyMemory<byte> bytes = default;
    BlobExtentLocation[] extents = null;
    BlobPartSummary[] parts = null;
    var kind = reader.ReadByte();
    switch (kind)
    {
      case WithBytes:
        bytes = reader.ReadBytes();
        break;
      case WithExtents:
        extents = ReadExtents(ref reader);
        break;
      case WithParts:
      case WithAppends:
        parts = ReadPartSummaries(ref reader);
        break;
      default:
        throw new InvalidDataException("The layout of a download has a kind that does not exist.");
    }
    var volumes = reader.ReadLongs();
    reader.EnsureEnd();
    return new BlobLayout(properties, writeId, extentKey, lease, offset, length, bytes, extents, parts, volumes) { Appended = kind == WithAppends };
  }

  /// <summary>The extents of a part a download reads, with the volumes that hold them.</summary>
  internal static void WritePartLayout(FormatWriter writer, IReadOnlyList<BlobExtentLocation> extents,
      IReadOnlyList<long> volumes)
  {
    WriteExtents(writer, extents);
    writer.WriteLongs(volumes);
  }

  internal static (BlobExtentLocation[] Extents, long[] Volumes) ReadPartLayout(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var extents = ReadExtents(ref reader);
    var volumes = reader.ReadLongs();
    reader.EnsureEnd();
    return (extents, volumes);
  }
}
