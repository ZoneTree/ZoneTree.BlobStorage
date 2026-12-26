using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using ZoneTree.Composite;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Cuts the sorted records of a container into chunks named by their content. Where a chunk ends depends on the record
/// there alone, so a change moves the ends around it and every other chunk stays the same as in the backup before.
/// </summary>
/// <remarks>
/// The rows of a chunk are int key length, int value length, key and value, little-endian, with keys as the container
/// has them, without its ID. As an object, a chunk is a byte for its compression, an int for the length of its rows,
/// and the rows.
/// </remarks>
internal static class RecordChunks
{
  internal const int HashLength = SHA256.HashSizeInBytes;
  internal const int RowHeader = 2 * sizeof(int);
  const int MinimumSize = 32 * 1024;
  const int TypicalSize = 128 * 1024;
  const int MaximumSize = 1024 * 1024;
  const int ObjectHeader = 1 + sizeof(int);
  const byte Stored = 0;
  const byte Zstandard = 1;

  internal static void AppendRow(ArrayBufferWriter<byte> rows, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
  {
    var length = RowHeader + key.Length + value.Length;
    var row = rows.GetSpan(length);
    BinaryPrimitives.WriteInt32LittleEndian(row, key.Length);
    BinaryPrimitives.WriteInt32LittleEndian(row[sizeof(int)..], value.Length);
    key.CopyTo(row[RowHeader..]);
    value.CopyTo(row[(RowHeader + key.Length)..]);
    rows.Advance(length);
  }

  /// <summary>Whether a chunk ends after its last row. A row ends one as likely as it is large, so chunks have a typical size.</summary>
  internal static bool EndsAfter(ReadOnlySpan<byte> key, int rowLength, int chunkLength)
      => chunkLength >= MaximumSize ||
          chunkLength >= MinimumSize && XxHash3.HashToUInt64(key) / (double)ulong.MaxValue < (double)rowLength / TypicalSize;

  internal static byte[] Encode(ReadOnlySpan<byte> rows)
  {
    var content = new byte[ObjectHeader + ZstandardEncoder.GetMaxCompressedLength(rows.Length)];
    BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(1), rows.Length);
    if (ZstandardEncoder.TryCompress(rows, content.AsSpan(ObjectHeader), out var written) && written < rows.Length)
    {
      content[0] = Zstandard;
      return content[..(ObjectHeader + written)];
    }
    content[0] = Stored;
    rows.CopyTo(content.AsSpan(ObjectHeader));
    return content[..(ObjectHeader + rows.Length)];
  }

  /// <summary>Reads the rows of an object; false if they are not the ones its hash names.</summary>
  internal static bool TryDecode(ReadOnlySpan<byte> content, ReadOnlySpan<byte> hash, out byte[] rows)
  {
    rows = null;
    if (content.Length < ObjectHeader)
      return false;
    var compression = content[0];
    var length = BinaryPrimitives.ReadInt32LittleEndian(content[1..]);
    content = content[ObjectHeader..];
    // The length is not checked yet. No compression makes this little of so much.
    if (length <= 0 || length / 100_000 > content.Length)
      return false;
    if (compression == Stored)
      rows = content.ToArray();
    else
    {
      rows = new byte[length];
      if (compression != Zstandard || !ZstandardDecoder.TryDecompress(content, rows, out var written) || written != length)
        return false;
    }
    return rows.Length == length && SHA256.HashData(rows).AsSpan().SequenceEqual(hash);
  }

  /// <summary>Writes the rows of a chunk to the records of a container.</summary>
  internal static void Restore(ReadOnlySpan<byte> rows, IZoneTree<byte[], byte[]> tree, long container)
  {
    var prefix = CompositeKey.Create(container);
    while (rows.Length != 0)
    {
      if (rows.Length < RowHeader)
        throw new InvalidDataException("Invalid backup record.");
      var keyLength = BinaryPrimitives.ReadInt32LittleEndian(rows);
      var valueLength = BinaryPrimitives.ReadInt32LittleEndian(rows[sizeof(int)..]);
      if (keyLength <= 0 || valueLength <= 0 || (long)keyLength + valueLength > rows.Length - RowHeader)
        throw new InvalidDataException("Invalid backup record length.");
      tree.Upsert([.. prefix, .. rows.Slice(RowHeader, keyLength)], rows.Slice(RowHeader + keyLength, valueLength).ToArray());
      rows = rows[(RowHeader + keyLength + valueLength)..];
    }
  }
}
