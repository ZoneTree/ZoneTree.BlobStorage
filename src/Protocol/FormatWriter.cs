using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace ZoneTree.BlobStorage.Protocol;

internal readonly struct FormatWriter(IBufferWriter<byte> output)
{
  /// <summary>The most chars of a string written in one pass: its UTF-8 bytes, three for a char at most, fit a one-byte length.</summary>
  const int OnePassChars = 42;

  static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  /// <summary>The ordinal order of a map's keys, as one delegate, so a sort of them allocates none.</summary>
  static readonly Comparison<string> OrdinalOrder = string.CompareOrdinal;

  /// <summary>The buffer the writer writes into, where a value that writes its own bytes writes them after the writer's.</summary>
  public IBufferWriter<byte> Buffer => output;

  /// <summary>Makes room in the buffer for about so many bytes, so writing them grows it once at most.</summary>
  public void Reserve(int sizeHint)
  {
    if (sizeHint > 0)
      output.GetSpan(sizeHint);
  }

  public void WriteByte(byte value)
  {
    output.GetSpan(1)[0] = value;
    output.Advance(1);
  }

  public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

  public void WriteVarUInt(ulong value)
  {
    var span = output.GetSpan(10);
    var length = 0;
    while (value >= 0x80)
    {
      span[length++] = (byte)(value | 0x80);
      value >>= 7;
    }
    span[length++] = (byte)value;
    output.Advance(length);
  }

  public void WriteLong(long value) => WriteVarUInt((ulong)((value << 1) ^ (value >> 63)));

  public void WriteBytes(ReadOnlySpan<byte> value)
  {
    WriteVarUInt((ulong)value.Length);
    WriteRaw(value);
  }

  /// <summary>Writes bytes, or null, which stays apart from empty bytes.</summary>
  public void WriteOptionalBytes(byte[] value)
  {
    if (value == null)
    {
      WriteVarUInt(0);
      return;
    }
    WriteVarUInt((ulong)value.Length + 1);
    WriteRaw(value);
  }

  /// <summary>Writes bytes as they are, with no length: values written before, or a payload whose length is known.</summary>
  public void WriteRaw(ReadOnlySpan<byte> value)
  {
    if (value.Length == 0)
      return;
    value.CopyTo(output.GetSpan(value.Length));
    output.Advance(value.Length);
  }

  /// <summary>Writes a string; null and empty strings stay apart.</summary>
  /// <exception cref="ArgumentException">The string has a surrogate without its pair, which UTF-8 cannot hold.</exception>
  public void WriteString(string value)
  {
    if (value == null)
    {
      WriteVarUInt(0);
      return;
    }
    if (value.Length <= OnePassChars)
    {
      var span = output.GetSpan(1 + value.Length * 3);
      if (Utf8.FromUtf16(value, span[1..], out var read, out var written, replaceInvalidSequences: false) != OperationStatus.Done)
        throw Unpaired(read);
      span[0] = (byte)(written + 1);
      output.Advance(written + 1);
      return;
    }
    int length;
    try
    {
      length = StrictUtf8.GetByteCount(value);
    }
    catch (EncoderFallbackException error)
    {
      throw Unpaired(error.Index);
    }
    WriteVarUInt((ulong)length + 1);
    output.Advance(StrictUtf8.GetBytes(value, output.GetSpan(length)));
  }

  public void WriteGuid(Guid value)
  {
    value.TryWriteBytes(output.GetSpan(16));
    output.Advance(16);
  }

  /// <summary>Writes strings in their order.</summary>
  public void WriteStrings(IReadOnlyList<string> values)
  {
    WriteVarUInt((ulong)values.Count);
    for (var i = 0; i < values.Count; ++i)
      WriteString(values[i]);
  }

  /// <summary>Writes strings in their order, or null, which stays apart from no strings.</summary>
  public void WriteOptionalStrings(IReadOnlyList<string> values)
  {
    if (values == null)
    {
      WriteVarUInt(0);
      return;
    }
    WriteVarUInt((ulong)values.Count + 1);
    for (var i = 0; i < values.Count; ++i)
      WriteString(values[i]);
  }

  /// <summary>Writes longs in their order.</summary>
  public void WriteLongs(IReadOnlyList<long> values)
  {
    WriteVarUInt((ulong)values.Count);
    for (var i = 0; i < values.Count; ++i)
      WriteLong(values[i]);
  }

  /// <summary>Writes longs in their order, or null, which stays apart from no longs.</summary>
  public void WriteOptionalLongs(IReadOnlyList<long> values)
  {
    if (values == null)
    {
      WriteVarUInt(0);
      return;
    }
    WriteVarUInt((ulong)values.Count + 1);
    for (var i = 0; i < values.Count; ++i)
      WriteLong(values[i]);
  }

  /// <summary>Writes guids in their order.</summary>
  public void WriteGuids(IReadOnlyList<Guid> values)
  {
    WriteVarUInt((ulong)values.Count);
    for (var i = 0; i < values.Count; ++i)
      WriteGuid(values[i]);
  }

  /// <summary>
  /// Writes a map of strings in the ordinal order of its keys, so a map has one encoding whatever order it holds its
  /// entries in. A null map is written as an empty one.
  /// </summary>
  public void WriteStringMap(IReadOnlyDictionary<string, string> map)
      => WriteMap(map, static (writer, value) => writer.WriteString(value));

  /// <summary>
  /// Writes a map with keys of strings: its count, then each key and its value, which a writer writes, in the ordinal
  /// order of the keys, so a map has one encoding whatever order it holds its entries in. A null map is written as an
  /// empty one.
  /// </summary>
  public void WriteMap<TValue>(IReadOnlyDictionary<string, TValue> map, Action<FormatWriter, TValue> writeValue)
  {
    var count = map?.Count ?? 0;
    WriteVarUInt((ulong)count);
    if (count == 0)
      return;
    var keys = ArrayPool<string>.Shared.Rent(count);
    try
    {
      if (map is Dictionary<string, TValue> dictionary)
        dictionary.Keys.CopyTo(keys, 0);
      else
      {
        var at = 0;
        foreach (var key in map.Keys)
          keys[at++] = key;
      }
      keys.AsSpan(0, count).Sort(OrdinalOrder);
      for (var i = 0; i < count; ++i)
      {
        WriteString(keys[i]);
        writeValue(this, map[keys[i]]);
      }
    }
    finally
    {
      ArrayPool<string>.Shared.Return(keys, clearArray: true);
    }
  }

  static ArgumentException Unpaired(int index)
      => new($"A string is not valid UTF-16: the surrogate at index {index} has no pair, so UTF-8 cannot hold it.");
}
