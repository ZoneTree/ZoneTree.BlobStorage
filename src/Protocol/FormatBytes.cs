using System.Buffers;

namespace ZoneTree.BlobStorage.Protocol;

internal delegate T FieldsReader<out T>(ref FormatReader reader);

internal static class FormatBytes
{
  /// <summary>Reads a value that is the whole of its bytes.</summary>
  /// <exception cref="InvalidDataException">The bytes are not the value, or hold more than it.</exception>
  internal static T Read<T>(ReadOnlyMemory<byte> bytes, FieldsReader<T> read)
  {
    var reader = new FormatReader(bytes);
    var value = read(ref reader);
    reader.EnsureEnd();
    return value;
  }

  /// <summary>
  /// The largest buffer a thread keeps for its next write: one that holds the largest blob record, an inline blob's bytes
  /// with its fields. A larger one is left to the collector.
  /// </summary>
  const int MostKept = 128 * 1024;

  const int SmallestBuffer = 256;

  [ThreadStatic]
  static ArrayBufferWriter<byte> Kept;

  /// <summary>Writes a value into an array of exactly its bytes.</summary>
  /// <param name="value">Value to encode.</param>
  /// <param name="write">Writes the value to the buffer.</param>
  /// <param name="sizeHint">
  /// About how many bytes the value takes, which the buffer has room for before the write starts, so a large value grows
  /// it once; zero for a value that fits a small buffer.
  /// </param>
  internal static byte[] Of<T>(T value, Action<FormatWriter, T> write, int sizeHint = 0)
  {
    var buffer = Take(sizeHint);
    try
    {
      write(new FormatWriter(buffer), value);
      return buffer.WrittenSpan.ToArray();
    }
    finally
    {
      Keep(buffer);
    }
  }

  /// <summary>
  /// A buffer for one write, with room for about so many bytes: the one the thread kept if it has one. A write inside
  /// that write, as of a record a record holds, takes a buffer of its own, as the thread keeps none while the outer one
  /// is out.
  /// </summary>
  internal static ArrayBufferWriter<byte> Take(int sizeHint = 0)
  {
    var buffer = Kept ?? new ArrayBufferWriter<byte>(Math.Max(SmallestBuffer, sizeHint));
    Kept = null;
    // A kept buffer grows to the hint once, before the write starts.
    if (sizeHint > buffer.FreeCapacity)
      buffer.GetSpan(sizeHint);
    return buffer;
  }

  /// <summary>Gives a buffer <see cref="Take"/> returned back to the thread, for its next write.</summary>
  internal static void Keep(ArrayBufferWriter<byte> buffer)
  {
    if (buffer.Capacity > MostKept)
      return;
    buffer.ResetWrittenCount();
    Kept = buffer;
  }

  /// <summary>The size hint of a buffer for a value that takes at most so many bytes: the bytes, or the most an array holds.</summary>
  internal static int SizeHint(long mostBytes) => (int)Math.Clamp(mostBytes, 0, Array.MaxLength);

  /// <summary>The most bytes a varint of 32 bits takes, as of a length or a count.</summary>
  internal const int MostVarIntBytes = 5;

  /// <summary>The most bytes a long takes: a zigzag varint of 64 bits.</summary>
  internal const int MostLongBytes = 10;

  /// <summary>
  /// The most bytes a string takes, as <see cref="FormatWriter.WriteString"/> writes it: its length, then at most three
  /// UTF-8 bytes for each char, as a surrogate pair takes four for its two chars.
  /// </summary>
  internal static long MostBytes(string text) => text == null ? 1 : MostVarIntBytes + 3L * text.Length;

  /// <summary>The most bytes a map of strings takes, as <see cref="FormatWriter.WriteStringMap"/> writes it.</summary>
  internal static long MostBytes(IReadOnlyDictionary<string, string> map)
  {
    long bytes = MostVarIntBytes;
    if (map == null || map.Count == 0)
      return bytes;
    if (map is Dictionary<string, string> dictionary)
    {
      foreach (var (key, value) in dictionary)
        bytes += MostBytes(key) + MostBytes(value);
      return bytes;
    }
    foreach (var (key, value) in map)
      bytes += MostBytes(key) + MostBytes(value);
    return bytes;
  }

  /// <summary>
  /// The most bytes records of keys and values take after a format byte and their count: each key and value as bytes
  /// with their lengths, or a null value as none.
  /// </summary>
  internal static long MostBytes(IReadOnlyList<(byte[] Key, byte[] Value)> records)
  {
    long bytes = 1 + MostVarIntBytes;
    for (var i = 0; i < records.Count; ++i)
      bytes += 2 * MostVarIntBytes + records[i].Key.Length + (records[i].Value?.Length ?? 0);
    return bytes;
  }
}
