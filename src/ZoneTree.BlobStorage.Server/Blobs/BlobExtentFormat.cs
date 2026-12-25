using System.Buffers.Binary;
using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// An extent: a run of a blob's bytes in a volume, after a header that holds the key it was written for, the write and the
/// extent's place in it, and holds a checksum of each block of the bytes. A header holds no position, so
/// an extent copies to another volume as it is. Every extent starts at a multiple of eight bytes.
/// </summary>
/// <remarks>
/// A header: uint32 magic, uint32 header length, 16 bytes write id, uint32 extent index, uint32 block
/// size, int64 payload length, uint16 key length, the key, uint64 checksum of each block, and
/// uint64 checksum of the header before it; little-endian, with XxHash3 checksums.
/// </remarks>
internal static class BlobExtentFormat
{
  internal const uint Magic = 0x5842545A;
  internal const int BlockSize = 64 * 1024;
  internal const int Alignment = BlobExtentLocation.Alignment;
  const int FixedLength = 42;
  const int MinimumHeaderLength = FixedLength + sizeof(ulong);

  /// <summary>The most bytes of a blob one extent holds; a write splits longer runs into several extents.</summary>
  internal const int MaximumPayload = 4 * 1024 * 1024;

  /// <summary>The longest header: the longest key, a blob's, with the checksums of the largest extent.</summary>
  internal const int MaximumHeaderLength = FixedLength + MaximumKeyLength + sizeof(ulong) * (MaximumPayload / BlockSize) + sizeof(ulong);

  /// <summary>
  /// The longest key an extent holds: a blob's, its kind's 2 bytes, then its name's tag, at most 3 bytes for each of its
  /// chars, and the 2 bytes that end it.
  /// </summary>
  const int MaximumKeyLength = 5 + 3 * BlobNames.MaximumBlobLength;

  internal static int Blocks(long payloadLength) => (int)((payloadLength + BlockSize - 1) / BlockSize);

  /// <summary>The extents that bytes written at once take.</summary>
  internal static int Extents(int length) => (length + MaximumPayload - 1) / MaximumPayload;

  /// <summary>The bytes of an extent among those that bytes written at once take.</summary>
  internal static ReadOnlyMemory<byte> PayloadOf(ReadOnlyMemory<byte> bytes, int index)
  {
    var start = index * MaximumPayload;
    return bytes.Slice(start, Math.Min(MaximumPayload, bytes.Length - start));
  }

  internal static long Align(long position) => (position + Alignment - 1) & ~(long)(Alignment - 1);

  /// <summary>The index an extent of a part carries: its part's number and its place in the part.</summary>
  internal static int PartIndex(int part, int extent) => WireBlobLayouts.PartIndex(part, extent);

  /// <summary>Whether an extent's index is of a part's extent, rather than of a blob in one request.</summary>
  internal static bool IsPartIndex(int index) => WireBlobLayouts.IsPartIndex(index);

  /// <summary>The part's number and the extent's place in it, of a part's extent.</summary>
  internal static (int Part, int Extent) SplitPartIndex(int index) => WireBlobLayouts.SplitPartIndex(index);

  internal static int HeaderLength(int keyBytes, long payloadLength)
      => FixedLength + keyBytes + sizeof(ulong) * Blocks(payloadLength) + sizeof(ulong);

  /// <summary>The header of an extent of a blob's bytes, written for the key of a record.</summary>
  internal static byte[] CreateHeader(ReadOnlySpan<byte> key, Guid writeId, int index, ReadOnlySpan<byte> payload)
  {
    var keyBytes = key.Length;
    var header = new byte[HeaderLength(keyBytes, payload.Length)];
    var span = header.AsSpan();
    BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
    BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)header.Length);
    writeId.TryWriteBytes(span[8..]);
    BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)index);
    BinaryPrimitives.WriteUInt32LittleEndian(span[28..], BlockSize);
    BinaryPrimitives.WriteInt64LittleEndian(span[32..], payload.Length);
    BinaryPrimitives.WriteUInt16LittleEndian(span[40..], (ushort)keyBytes);
    key.CopyTo(span[FixedLength..]);
    var checksums = span[(FixedLength + keyBytes)..];
    for (var block = 0; block < Blocks(payload.Length); ++block)
    {
      var start = block * BlockSize;
      BinaryPrimitives.WriteUInt64LittleEndian(checksums[(block * sizeof(ulong))..],
          XxHash3.HashToUInt64(payload.Slice(start, Math.Min(BlockSize, payload.Length - start))));
    }
    BinaryPrimitives.WriteUInt64LittleEndian(span[^sizeof(ulong)..], XxHash3.HashToUInt64(span[..^sizeof(ulong)]));
    return header;
  }

  /// <summary>Reads the length of the header that bytes start with, if they start with a header.</summary>
  internal static bool TryReadLength(ReadOnlySpan<byte> bytes, out int length)
  {
    length = 0;
    if (bytes.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic)
      return false;
    var stated = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
    if (stated is < MinimumHeaderLength or > MaximumHeaderLength)
      return false;
    length = (int)stated;
    return true;
  }

  /// <summary>Reads a header that bytes start with, if they hold a whole one with its checksums intact.</summary>
  internal static bool TryRead(ReadOnlySpan<byte> bytes, out ExtentHeader header)
  {
    header = default;
    if (!TryReadLength(bytes, out var length) || length > bytes.Length)
      return false;
    var span = bytes[..length];
    if (BinaryPrimitives.ReadUInt64LittleEndian(span[^sizeof(ulong)..]) != XxHash3.HashToUInt64(span[..^sizeof(ulong)]))
      return false;
    var payloadLength = BinaryPrimitives.ReadInt64LittleEndian(span[32..]);
    var keyBytes = BinaryPrimitives.ReadUInt16LittleEndian(span[40..]);
    if (BinaryPrimitives.ReadUInt32LittleEndian(span[28..]) != BlockSize || payloadLength is < 0 or > MaximumPayload ||
        HeaderLength(keyBytes, payloadLength) != length)
      return false;
    header = new ExtentHeader(length, new Guid(span.Slice(8, 16)), (int)BinaryPrimitives.ReadUInt32LittleEndian(span[24..]),
        payloadLength, FixedLength + keyBytes, keyBytes);
    return true;
  }

  /// <summary>The key a header holds, the one its extent was written for.</summary>
  internal static byte[] KeyOf(ReadOnlySpan<byte> header, in ExtentHeader read)
      => header.Slice(FixedLength, read.KeyBytes).ToArray();

  /// <summary>Whether a header holds a key.</summary>
  internal static bool Holds(ReadOnlySpan<byte> header, in ExtentHeader read, ReadOnlySpan<byte> key)
      => header.Slice(FixedLength, read.KeyBytes).SequenceEqual(key);

  /// <summary>Whether a block of an extent's bytes matches the checksum its header holds.</summary>
  internal static bool BlockMatches(ReadOnlySpan<byte> header, in ExtentHeader read, int block, ReadOnlySpan<byte> bytes)
      => BinaryPrimitives.ReadUInt64LittleEndian(header[(read.ChecksumsOffset + block * sizeof(ulong))..]) == XxHash3.HashToUInt64(bytes);
}

/// <summary>An extent's header as it was read.</summary>
/// <param name="Length">The header's length.</param>
/// <param name="WriteId">The write of the blob the extent belongs to.</param>
/// <param name="Index">The extent's place among the blob's extents.</param>
/// <param name="PayloadLength">The length of the blob's bytes the extent holds.</param>
/// <param name="ChecksumsOffset">Where the block checksums start in the header.</param>
/// <param name="KeyBytes">The length of the key the extent was written for.</param>
internal readonly record struct ExtentHeader(int Length, Guid WriteId, int Index, long PayloadLength, int ChecksumsOffset, int KeyBytes)
{
  /// <summary>The bytes the extent takes in its volume, up to where the next one starts.</summary>
  internal long StoredLength => BlobExtentFormat.Align(Length + PayloadLength);
}
