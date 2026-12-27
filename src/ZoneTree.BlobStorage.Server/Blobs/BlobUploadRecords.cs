using System.Buffers.Binary;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// An upload in parts as its container's records hold it, under its id: the blob it creates, by name or as a
/// staged blob with the upload's id, the options it began with, when it began, whether it ends with the
/// connection that began it, as the uploads the client makes of a large blob do, and when it last stored a part, or
/// began, as <see cref="ActivityPrecision"/> says.
/// </summary>
/// <remarks>The layout: byte format, string name or null for a stage, upload options, long ticks started, bool ephemeral, long ticks active.</remarks>
internal sealed record BlobUploadRecord(string Name, BlobUploadOptions Options, long StartedTicks, bool Ephemeral, long ActiveTicks)
{
  const byte Format = 1;

  /// <summary>
  /// How far <see cref="ActiveTicks"/> may lag behind the last part, so that parts which follow each other closely do
  /// not each write the upload's record as well.
  /// </summary>
  internal static readonly TimeSpan ActivityPrecision = TimeSpan.FromMinutes(1);

  /// <summary>Whether a part stored now has to renew when the upload was last active.</summary>
  internal bool NeedsRenewal(long now) => !Ephemeral && now - ActiveTicks >= ActivityPrecision.Ticks;

  /// <summary>Whether the upload has certainly stored no part for a time. One that ends with its connection is never idle.</summary>
  internal bool IsIdle(TimeSpan limit, long now) => !Ephemeral && now - ActivityPrecision.Ticks - limit.Ticks >= ActiveTicks;

  /// <summary>Whether the upload stages a blob, which has no name.</summary>
  internal bool Stages => Name == null;

  /// <summary>The key of the blob the upload creates, which the extents of its parts name.</summary>
  internal byte[] TargetOf(Guid writeId) => Stages ? BlobKeys.OfStage(writeId) : BlobKeys.OfBlob(Name);

  internal byte[] Encode() => FormatBytes.Of(this, static (writer, upload) =>
  {
    writer.WriteByte(Format);
    writer.WriteString(upload.Name);
    WireBlobs.WriteUploadOptions(writer, upload.Options);
    writer.WriteLong(upload.StartedTicks);
    writer.WriteBool(upload.Ephemeral);
    writer.WriteLong(upload.ActiveTicks);
  }, FormatBytes.SizeHint(MostBytes()));

  /// <summary>The most bytes the record takes, the size hint of its buffer: its format, name, options, start, flag and last activity.</summary>
  internal long MostBytes() => 1 + FormatBytes.MostBytes(Name) + WireBlobs.MostBytes(Options) + 2 * FormatBytes.MostLongBytes + 1;

  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal static BlobUploadRecord Decode(ReadOnlySpan<byte> key, byte[] value)
  {
    try
    {
      var reader = new FormatReader(value);
      if (reader.ReadByte() != Format)
        throw new InvalidDataException();
      var record = new BlobUploadRecord(reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadLong(), reader.ReadBool(), reader.ReadLong());
      reader.EnsureEnd();
      return record;
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
    {
      throw new BlobCorruptionException($"The record of {BlobKeys.Describe(key)} is malformed.");
    }
  }
}

/// <summary>
/// A part as its container's records hold it, under its upload's id and its number: its size, the checksum of its
/// bytes, and the extents of its bytes in order. A blob the upload completed keeps the records of its parts.
/// </summary>
/// <remarks>The layout: byte format, long size, uint64 checksum, varint count, count extents.</remarks>
internal sealed record BlobPartRecord(long Size, ulong Checksum, BlobExtentLocation[] Extents)
{
  const byte Format = 1;

  /// <summary>Stands for a part's record that cannot be read where a change replaces it.</summary>
  internal static readonly BlobPartRecord Unreadable = new(0, 0, []);

  internal BlobPart Part(int number) => new(number, Size, WireBlobs.ChecksumText(Checksum));

  /// <summary>This part with one of its extents in another place.</summary>
  internal BlobPartRecord WithExtent(int index, BlobExtentLocation location)
  {
    var extents = (BlobExtentLocation[])Extents.Clone();
    extents[index] = location;
    return this with { Extents = extents };
  }

  internal byte[] Encode() => FormatBytes.Of(this, static (writer, part) =>
  {
    writer.WriteByte(Format);
    writer.WriteLong(part.Size);
    Span<byte> checksum = stackalloc byte[sizeof(ulong)];
    BinaryPrimitives.WriteUInt64LittleEndian(checksum, part.Checksum);
    writer.WriteRaw(checksum);
    WireBlobLayouts.WriteExtents(writer, part.Extents);
  }, FormatBytes.SizeHint(MostBytes()));

  /// <summary>The most bytes the record takes, the size hint of its buffer: its format, size, checksum and extents.</summary>
  internal long MostBytes() => 1 + FormatBytes.MostLongBytes + sizeof(ulong) + WireBlobLayouts.MostBytes(Extents);

  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal static BlobPartRecord Decode(ReadOnlySpan<byte> key, byte[] value)
  {
    try
    {
      var reader = new FormatReader(value);
      if (reader.ReadByte() != Format)
        throw new InvalidDataException();
      var record = new BlobPartRecord(reader.ReadLong(), WireBlobLayouts.ReadChecksum(ref reader), WireBlobLayouts.ReadExtents(ref reader));
      reader.EnsureEnd();
      if (WireBlobLayouts.PayloadBytes(record.Extents) != record.Size)
        throw new InvalidDataException();
      return record;
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
    {
      throw new BlobCorruptionException($"The record of {BlobKeys.Describe(key)} is malformed.");
    }
  }
}
