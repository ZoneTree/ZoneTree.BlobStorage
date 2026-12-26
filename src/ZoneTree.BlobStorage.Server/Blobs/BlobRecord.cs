using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal readonly record struct BlobLink(long ExpiresTicks)
{
  internal bool HasExpired(long now) => now >= ExpiresTicks;
}

/// <summary>Where a version of a blob keeps its bytes.</summary>
internal enum BlobKind : byte
{
  /// <summary>In its record, for a small blob.</summary>
  Inline = 0,

  /// <summary>In extents its record lists in order, for a blob in one request.</summary>
  Extents = 1,

  /// <summary>In parts its record lists in order, each a record of its own under the version's write, for a blob an upload completed.</summary>
  Parts = 2,

  /// <summary>Nowhere: a delete marker among a blob's earlier versions.</summary>
  DeleteMarker = 3,

  /// <summary>In appends its record counts, each a part under the version's write, for an append blob.</summary>
  Appends = 4,
}

internal sealed record BlobRecord
{
  const byte Format = 1;
  const byte HasExtentKey = 1;
  const byte HasLink = 2;

  /// <summary>Stands for a record that cannot be read where a change replaces it: one blob or version of no known bytes.</summary>
  internal static readonly BlobRecord Unreadable = new() { Kind = BlobKind.Extents, Extents = [] };
  internal static readonly IReadOnlyDictionary<string, string> NoMetadata = ReadOnlyDictionary<string, string>.Empty;

  internal BlobKind Kind { get; init; }

  internal long Size { get; init; }

  /// <summary>The write that stored this version, which its parts or appends are under.</summary>
  internal Guid WriteId { get; init; }

  internal string ContentType { get; init; }

  /// <summary>
  /// The checksum of the blob's bytes; for a blob made of parts, of its parts' checksums; for an append blob, its
  /// appends' checksums chained.
  /// </summary>
  internal ulong Checksum { get; init; }

  internal long CreatedTicks { get; init; }

  internal long ModifiedTicks { get; init; }

  internal IReadOnlyDictionary<string, string> Metadata { get; init; } = NoMetadata;

  /// <summary>The key the extents of the blob's bytes name, when it is not the one the record is under; null otherwise.</summary>
  internal byte[] ExtentKey { get; init; }

  /// <summary>Expiration of a staged blob. Named blobs have no stage expiration.</summary>
  internal BlobLink? Link { get; init; }

  /// <summary>The bytes of an inline blob; empty otherwise.</summary>
  internal ReadOnlyMemory<byte> Bytes { get; init; }

  /// <summary>The extents of a blob in one request, in the order of its bytes; null otherwise.</summary>
  internal BlobExtentLocation[] Extents { get; init; }

  /// <summary>The parts of a blob an upload completed, in the order of its bytes; null otherwise.</summary>
  internal BlobPartSummary[] Parts { get; init; }

  /// <summary>The appends an append blob holds, numbered from 1; zero otherwise.</summary>
  internal int Appends { get; init; }

  internal bool IsInline => Kind == BlobKind.Inline;

  internal bool IsDeleteMarker => Kind == BlobKind.DeleteMarker;

  internal bool IsAppendBlob => Kind == BlobKind.Appends;

  /// <summary>Whether the version keeps its bytes in part records under its write: a blob made of parts, or an append blob.</summary>
  internal bool HasPartRecords => Kind is BlobKind.Parts or BlobKind.Appends;

  /// <summary>
  /// The tag of this version, for conditional requests: its write's id, and for an append blob the count of its
  /// appends, so each append changes it.
  /// </summary>
  internal string VersionTag => IsAppendBlob ? TagOf(WriteId) + "-" + Appends.ToString(CultureInfo.InvariantCulture) : TagOf(WriteId);

  internal static string TagOf(Guid writeId) => writeId.ToString("N");

  /// <summary>Reads the write's id from a version tag; false for text that is not one.</summary>
  internal static bool TryParseTag(string tag, out Guid writeId)
  {
    writeId = default;
    return tag is { Length: >= 32 } && (tag.Length == 32 || tag[32] == '-') && BlobKeys.TryParseUpload(tag[..32], out writeId);
  }

  internal string ChecksumText => Kind switch
  {
    BlobKind.Parts => WireBlobs.ChecksumText(Checksum, Parts.Length),
    BlobKind.Appends => WireBlobs.ChecksumText(Checksum, Appends),
    _ => WireBlobs.ChecksumText(Checksum)
  };

  /// <summary>The key the extents of a record under a key name.</summary>
  internal byte[] ExtentKeyUnder(byte[] key) => ExtentKey ?? key;

  /// <summary>
  /// The properties of the blob under a key: a name for a blob with one or an earlier version of it, a reference for a
  /// staged blob.
  /// </summary>
  internal BlobProperties Properties(string container, byte[] key)
  {
    var kind = BlobKeys.KindOf(key);
    var name = kind switch
    {
      BlobKeys.Blob => BlobKeys.NameOf(key),
      BlobKeys.Version => BlobKeys.ParseVersion(key).Name,
      _ => null
    };
    return Properties(container, name, kind == BlobKeys.Stage ? new BlobReference(container, BlobKeys.UploadId(BlobKeys.ParseStage(key))) : null);
  }

  internal BlobProperties Properties(string container, string name, BlobReference reference)
      => new(container, name, Size, VersionTag, ContentType, ChecksumText,
          new DateTimeOffset(CreatedTicks, TimeSpan.Zero), new DateTimeOffset(ModifiedTicks, TimeSpan.Zero), Metadata)
      {
        Reference = reference,
        IsAppendBlob = IsAppendBlob
      };

  /// <summary>This version with one of its extents in another place.</summary>
  internal BlobRecord WithExtent(int index, BlobExtentLocation location)
  {
    var extents = (BlobExtentLocation[])Extents.Clone();
    extents[index] = location;
    return this with { Extents = extents };
  }

  /// <summary>This version, under a key, moved to another key: its extents still name the key they were written for.</summary>
  internal BlobRecord MovedTo(byte[] key, byte[] to)
  {
    var extentKey = ExtentKeyUnder(key);
    return this with { ExtentKey = extentKey.AsSpan().SequenceEqual(to) ? null : extentKey };
  }

  /// <summary>A new append blob with no appends yet.</summary>
  internal static BlobRecord NewAppendBlob(BlobUploadOptions options, Guid writeId, long now) => new()
  {
    Kind = BlobKind.Appends, WriteId = writeId, ContentType = options?.ContentType, CreatedTicks = now, ModifiedTicks = now,
    Metadata = options?.Metadata is { Count: > 0 } metadata ? metadata : NoMetadata
  };

  /// <summary>This append blob with one more append of a length and a checksum.</summary>
  internal BlobRecord WithAppend(long length, ulong checksum, long now)
      => this with { Size = Size + length, Checksum = WireBlobs.ChainChecksum(Checksum, checksum), ModifiedTicks = now, Appends = Appends + 1 };

  /// <summary>A delete marker, which stands in a blob's earlier versions for when it was deleted.</summary>
  internal static BlobRecord DeleteMarker(long now) => new()
  {
    Kind = BlobKind.DeleteMarker, WriteId = Guid.NewGuid(), CreatedTicks = now, ModifiedTicks = now
  };

  internal byte[] Encode() => FormatBytes.Of(this, static (writer, record) =>
  {
    writer.WriteByte(Format);
    writer.WriteByte((byte)record.Kind);
    writer.WriteByte((byte)((record.ExtentKey != null ? HasExtentKey : 0) | (record.Link != null ? HasLink : 0)));
    writer.WriteLong(record.Size);
    writer.WriteGuid(record.WriteId);
    writer.WriteString(record.ContentType);
    Span<byte> checksum = stackalloc byte[sizeof(ulong)];
    BinaryPrimitives.WriteUInt64LittleEndian(checksum, record.Checksum);
    writer.WriteRaw(checksum);
    writer.WriteLong(record.CreatedTicks);
    writer.WriteLong(record.ModifiedTicks);
    writer.WriteStringMap(record.Metadata);
    if (record.ExtentKey != null)
      writer.WriteBytes(record.ExtentKey);
    if (record.Link is { } link)
    {
      writer.WriteLong(link.ExpiresTicks);
    }
    switch (record.Kind)
    {
      case BlobKind.Inline:
        writer.WriteBytes(record.Bytes.Span);
        break;
      case BlobKind.Extents:
        WireBlobLayouts.WriteExtents(writer, record.Extents);
        break;
      case BlobKind.Parts:
        WireBlobLayouts.WritePartSummaries(writer, record.Parts);
        break;
      case BlobKind.Appends:
        writer.WriteVarUInt((ulong)record.Appends);
        break;
    }
  }, FormatBytes.SizeHint(MostBytes()));

  /// <summary>
  /// The most bytes the record takes, the size hint of its buffer: its format, kind, flags, size, write, content type,
  /// checksum, times, metadata, extent key, stage expiration, and the bytes, extents, parts or appends of its kind.
  /// </summary>
  internal long MostBytes()
      => 3 + FormatBytes.MostLongBytes + 16 + FormatBytes.MostBytes(ContentType) + sizeof(ulong) + 2 * FormatBytes.MostLongBytes +
          FormatBytes.MostBytes(Metadata) + (ExtentKey == null ? 0 : FormatBytes.MostVarIntBytes + ExtentKey.Length) +
          (Link == null ? 0 : 1 + 2 * FormatBytes.MostLongBytes) + Kind switch
          {
            BlobKind.Inline => FormatBytes.MostVarIntBytes + Bytes.Length,
            BlobKind.Extents => WireBlobLayouts.MostBytes(Extents),
            BlobKind.Parts => WireBlobLayouts.MostBytes(Parts),
            BlobKind.Appends => FormatBytes.MostVarIntBytes,
            _ => 0
          };

  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal static BlobRecord Decode(ReadOnlySpan<byte> key, byte[] value)
  {
    try
    {
      var reader = new FormatReader(value);
      if (reader.ReadByte() != Format)
        throw new InvalidDataException();
      var kind = (BlobKind)reader.ReadByte();
      var flags = reader.ReadByte();
      if (!Enum.IsDefined(kind) || (flags & ~(HasExtentKey | HasLink)) != 0)
        throw new InvalidDataException();
      var size = reader.ReadLong();
      var writeId = reader.ReadGuid();
      var contentType = reader.ReadString();
      var checksum = WireBlobLayouts.ReadChecksum(ref reader);
      var created = reader.ReadLong();
      var modified = reader.ReadLong();
      var metadata = reader.ReadStringMap();
      var extentKey = (flags & HasExtentKey) != 0 ? KeyOf(reader.ReadBytes()) : null;
      BlobLink? link = null;
      if ((flags & HasLink) != 0)
      {
        link = new BlobLink(reader.ReadLong());
      }
      var record = new BlobRecord
      {
        Kind = kind, Size = size, WriteId = writeId, ContentType = contentType, Checksum = checksum, CreatedTicks = created,
        ModifiedTicks = modified, Metadata = metadata, ExtentKey = extentKey, Link = link,
        Bytes = kind == BlobKind.Inline ? reader.ReadBytes() : default,
        Extents = kind == BlobKind.Extents ? WireBlobLayouts.ReadExtents(ref reader) : null,
        Parts = kind == BlobKind.Parts ? WireBlobLayouts.ReadPartSummaries(ref reader) : null,
        Appends = kind == BlobKind.Appends ? reader.ReadInt() : 0
      };
      reader.EnsureEnd();
      // An append blob's size is its appends', which their own records hold.
      var stored = kind switch
      {
        BlobKind.Inline => record.Bytes.Length,
        BlobKind.Extents => WireBlobLayouts.PayloadBytes(record.Extents),
        BlobKind.Parts => WireBlobLayouts.PayloadBytes(record.Parts),
        _ => size
      };
      if (stored != size || kind == BlobKind.DeleteMarker && size != 0)
        throw new InvalidDataException();
      return record;
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
    {
      throw new BlobCorruptionException($"The record of {BlobKeys.Describe(key)} is malformed.");
    }
  }

  /// <summary>Reads what a listing names of a blob, without the rest of its record for every kind but an append blob's.</summary>
  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal static BlobItem DecodeItem(string name, byte[] value)
  {
    try
    {
      var reader = new FormatReader(value);
      if (reader.ReadByte() != Format)
        throw new InvalidDataException();
      var kind = (BlobKind)reader.ReadByte();
      // An append blob's version tag counts its appends, which its record holds at its end.
      if (kind == BlobKind.Appends)
      {
        var record = Decode(BlobKeys.OfBlob(name), value);
        return new BlobItem(name, record.Size, record.VersionTag, record.ContentType,
            new DateTimeOffset(record.ModifiedTicks, TimeSpan.Zero));
      }
      if (!Enum.IsDefined(kind))
        throw new InvalidDataException();
      reader.ReadByte();
      var size = reader.ReadLong();
      var writeId = reader.ReadGuid();
      var contentType = reader.ReadString();
      WireBlobLayouts.ReadChecksum(ref reader);
      reader.ReadLong();
      var modified = reader.ReadLong();
      return new BlobItem(name, size, TagOf(writeId), contentType, new DateTimeOffset(modified, TimeSpan.Zero));
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
    {
      throw new BlobCorruptionException($"The record of blob '{name}' is malformed.");
    }
  }

  /// <summary>A key a record names, read from its bytes: a composite key, which a records key never is empty.</summary>
  /// <exception cref="InvalidDataException">The bytes are not a records key.</exception>
  static byte[] KeyOf(ReadOnlyMemory<byte> bytes)
      => bytes.Length > 0 && Composite.CompositeKey.IsValid(bytes.Span) ? bytes.ToArray() : throw new InvalidDataException();
}
