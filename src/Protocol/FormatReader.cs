using System.Collections.ObjectModel;
using System.Text;

namespace ZoneTree.BlobStorage.Protocol;

internal struct FormatReader(ReadOnlyMemory<byte> data)
{
  static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  int position;

  public readonly bool End => position == data.Length;

  /// <summary>The bytes read so far.</summary>
  public readonly int Consumed => position;

  readonly int Left => data.Length - position;

  public byte ReadByte()
  {
    if (position >= data.Length)
      throw Malformed();
    return data.Span[position++];
  }

  public bool ReadBool() => ReadByte() switch
  {
    0 => false,
    1 => true,
    _ => throw Malformed()
  };

  public ulong ReadVarUInt()
  {
    var next = ReadByte();
    if (next < 0x80)
      return next;
    var value = (ulong)(next & 0x7F);
    for (var shift = 7; ; shift += 7)
    {
      next = ReadByte();
      // The tenth byte holds the last bit of 64, and a last byte of zero adds nothing its value needs.
      if (shift == 63 && next > 1)
        throw Malformed();
      value |= (ulong)(next & 0x7F) << shift;
      if (next < 0x80)
        return next == 0 ? throw Malformed() : value;
    }
  }

  public long ReadLong()
  {
    var value = ReadVarUInt();
    return (long)(value >> 1) ^ -(long)(value & 1);
  }

  public int ReadInt()
  {
    var value = ReadVarUInt();
    return value <= int.MaxValue ? (int)value : throw Malformed();
  }

  public uint ReadUInt()
  {
    var value = ReadVarUInt();
    return value <= uint.MaxValue ? (uint)value : throw Malformed();
  }

  /// <summary>
  /// Reads the count of a list whose items take a byte each at least, as every value of the format does: no more than
  /// the bytes left, so a list read with it allocates no more than its input could hold.
  /// </summary>
  public int ReadCount()
  {
    var count = ReadInt();
    return count <= Left ? count : throw Malformed();
  }

  /// <summary>Reads the count of a list, as <see cref="ReadCount()"/> does. More than the maximum are malformed.</summary>
  public int ReadCount(int maximum)
  {
    var count = ReadCount();
    return count <= maximum ? count : throw Malformed();
  }

  /// <summary>Reads the count of an optional list, as <see cref="ReadCount()"/> does; -1 for null.</summary>
  public int ReadOptionalCount()
  {
    var count = ReadVarUInt();
    if (count == 0)
      return -1;
    return count - 1 <= (ulong)Left ? (int)(count - 1) : throw Malformed();
  }

  /// <summary>The bytes after what was read, for a part of the input that its own reader reads; the reader is then at its end.</summary>
  public ReadOnlyMemory<byte> ReadRest()
  {
    var rest = data[position..];
    position = data.Length;
    return rest;
  }

  public ReadOnlyMemory<byte> ReadBytes() => Take(ReadInt());

  /// <summary>Reads bytes, or null, as <see cref="FormatWriter.WriteOptionalBytes"/> wrote them, into an array of their own.</summary>
  public byte[] ReadOptionalBytes()
  {
    var length = ReadOptionalCount();
    return length < 0 ? null : Take(length).ToArray();
  }

  public string ReadString()
  {
    var length = ReadVarUInt();
    if (length == 0)
      return null;
    if (length - 1 > (ulong)Left)
      throw Malformed();
    var count = (int)(length - 1);
    string value;
    try
    {
      value = StrictUtf8.GetString(data.Span.Slice(position, count));
    }
    catch (DecoderFallbackException)
    {
      throw Malformed();
    }
    position += count;
    return value;
  }

  public Guid ReadGuid() => new(Take(16).Span);

  /// <summary>Reads strings, as <see cref="FormatWriter.WriteStrings"/> wrote them. More than the maximum are malformed.</summary>
  public string[] ReadStrings(int maximum = int.MaxValue)
  {
    var values = new string[ReadCount(maximum)];
    for (var i = 0; i < values.Length; ++i)
      values[i] = ReadString();
    return values;
  }

  /// <summary>Reads strings, or null, as <see cref="FormatWriter.WriteOptionalStrings"/> wrote them.</summary>
  public string[] ReadOptionalStrings()
  {
    var count = ReadOptionalCount();
    if (count < 0)
      return null;
    var values = new string[count];
    for (var i = 0; i < count; ++i)
      values[i] = ReadString();
    return values;
  }

  /// <summary>Reads longs, as <see cref="FormatWriter.WriteLongs"/> wrote them.</summary>
  public long[] ReadLongs()
  {
    var values = new long[ReadCount()];
    for (var i = 0; i < values.Length; ++i)
      values[i] = ReadLong();
    return values;
  }

  /// <summary>Reads longs, or null, as <see cref="FormatWriter.WriteOptionalLongs"/> wrote them.</summary>
  public long[] ReadOptionalLongs()
  {
    var count = ReadOptionalCount();
    if (count < 0)
      return null;
    var values = new long[count];
    for (var i = 0; i < count; ++i)
      values[i] = ReadLong();
    return values;
  }

  /// <summary>Reads guids, as <see cref="FormatWriter.WriteGuids"/> wrote them.</summary>
  public Guid[] ReadGuids()
  {
    var values = new Guid[ReadCount()];
    for (var i = 0; i < values.Length; ++i)
      values[i] = ReadGuid();
    return values;
  }

  /// <summary>
  /// Reads a map of strings, as <see cref="FormatWriter.WriteStringMap"/> wrote it: its keys are in their ordinal order,
  /// each once, and none is null.
  /// </summary>
  public IReadOnlyDictionary<string, string> ReadStringMap()
  {
    var count = ReadCount();
    if (count == 0)
      return ReadOnlyDictionary<string, string>.Empty;
    var map = new Dictionary<string, string>(count, StringComparer.Ordinal);
    string previous = null;
    for (var i = 0; i < count; ++i)
    {
      var key = ReadString();
      if (key == null || (previous != null && string.CompareOrdinal(previous, key) >= 0))
        throw Malformed();
      map.Add(key, ReadString());
      previous = key;
    }
    return map;
  }

  public void ReadFormat(byte format, string what)
  {
    var found = ReadByte();
    if (found != format)
      throw new InvalidDataException($"{what} has format {found}, not {format}.");
  }

  /// <summary>Throws unless the whole input was read.</summary>
  public readonly void EnsureEnd()
  {
    if (!End)
      throw Malformed();
  }

  public static InvalidDataException Malformed() => new("Malformed blob data.");

  ReadOnlyMemory<byte> Take(int length)
  {
    if (length > Left)
      throw Malformed();
    var bytes = data.Slice(position, length);
    position += length;
    return bytes;
  }
}
