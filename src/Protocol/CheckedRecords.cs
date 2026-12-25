using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;

namespace ZoneTree.BlobStorage.Protocol;

internal static class CheckedRecords
{
  /// <summary>The bytes of a record's header: its payload's length and checksum.</summary>
  internal const int HeaderLength = sizeof(int) + sizeof(ulong);

  /// <summary>Appends a record whose payload a writer writes, straight into the buffer.</summary>
  internal static void Write<T>(ArrayBufferWriter<byte> output, T value, Action<FormatWriter, T> write)
  {
    var start = output.WrittenCount;
    output.GetSpan(HeaderLength)[..HeaderLength].Clear();
    output.Advance(HeaderLength);
    write(new FormatWriter(output), value);
    // The header is written once the payload is, in the buffer's own array, which the payload may have grown.
    var record = MemoryMarshal.AsMemory(output.WrittenMemory).Span[start..];
    var payload = record[HeaderLength..];
    BinaryPrimitives.WriteInt32LittleEndian(record, payload.Length);
    BinaryPrimitives.WriteUInt64LittleEndian(record[sizeof(int)..], XxHash3.HashToUInt64(payload));
  }

  /// <summary>
  /// Reads the record at a position, and moves past it; false at the end of the log, and at a record that is cut
  /// short or damaged, where the position stays.
  /// </summary>
  internal static bool TryRead(ReadOnlyMemory<byte> log, ref int position, out ReadOnlyMemory<byte> payload)
  {
    payload = default;
    var span = log.Span;
    if (span.Length - position < HeaderLength)
      return false;
    var length = BinaryPrimitives.ReadInt32LittleEndian(span[position..]);
    if (length < 0 || span.Length - position - HeaderLength < length)
      return false;
    var body = log.Slice(position + HeaderLength, length);
    if (XxHash3.HashToUInt64(body.Span) != BinaryPrimitives.ReadUInt64LittleEndian(span[(position + sizeof(int))..]))
      return false;
    payload = body;
    position += HeaderLength + length;
    return true;
  }
}
