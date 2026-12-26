using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The changes one write makes to a container's records, each a key and what it holds from here on, or nothing for a
/// key the write deletes. They apply together: a change of several keys is written as an intent first, which a store
/// that opens on it finishes. What each change counts in and out, the bytes its records use and the parts it leaves
/// behind, the store works out from the records the keys held before.
/// </summary>
internal sealed class BlobChanges
{
  // Most changes are of one key, or of two.
  readonly List<Change> Entries = new(2);

  /// <summary>A key and what it holds after the change: a blob's or a part's record, other bytes, or null for none.</summary>
  internal readonly record struct Change(byte[] Key, object Value)
  {
    internal byte[] Encoded => Value switch
    {
      BlobRecord record => record.Encode(),
      BlobPartRecord part => part.Encode(),
      byte[] bytes => bytes,
      _ => null
    };

    /// <summary>The extents the key's new record points at; null for none.</summary>
    internal BlobExtentLocation[] Extents => Value switch
    {
      BlobRecord record => record.Extents,
      BlobPartRecord part => part.Extents,
      _ => null
    };
  }

  internal List<Change> Items => Entries;

  internal int Count => Entries.Count;

  /// <summary>Writes a version of a blob under its key: a blob's, an earlier version's, or a staged blob's.</summary>
  internal BlobChanges Put(byte[] key, BlobRecord record) => Add(key, record);

  /// <summary>Writes a part's record.</summary>
  internal BlobChanges Put(byte[] key, BlobPartRecord part) => Add(key, part);

  /// <summary>Writes a record that counts nothing, as an upload's.</summary>
  internal BlobChanges Put(byte[] key, byte[] value) => Add(key, value);

  internal BlobChanges Delete(byte[] key) => Add(key, null);

  BlobChanges Add(byte[] key, object value)
  {
    foreach (var entry in Entries)
      if (entry.Key.AsSpan().SequenceEqual(key))
        throw new InvalidOperationException($"A change of a container's records changes the {BlobKeys.Describe(key)} once.");
    Entries.Add(new Change(key, value));
    return this;
  }

  /// <summary>The bytes of an intent: byte format, varint count, count times (bytes key, optional bytes value, null to delete).</summary>
  internal static byte[] EncodeIntent(IReadOnlyList<(byte[] Key, byte[] Value)> changes) => FormatBytes.Of(changes, static (writer, changes) =>
  {
    writer.WriteByte(IntentFormat);
    writer.WriteVarUInt((ulong)changes.Count);
    for (var i = 0; i < changes.Count; ++i)
    {
      writer.WriteBytes(changes[i].Key);
      writer.WriteOptionalBytes(changes[i].Value);
    }
  }, FormatBytes.SizeHint(FormatBytes.MostBytes(changes)));

  const byte IntentFormat = 1;

  /// <exception cref="InvalidDataException">The intent cannot be read.</exception>
  internal static (byte[] Key, byte[] Value)[] DecodeIntent(byte[] value)
  {
    var reader = new FormatReader(value);
    if (reader.ReadByte() != IntentFormat)
      throw new InvalidDataException("An intent of a container's records has a format that does not exist.");
    var changes = new (byte[], byte[])[reader.ReadCount()];
    for (var index = 0; index < changes.Length; ++index)
      changes[index] = (KeyOf(reader.ReadBytes()), reader.ReadOptionalBytes());
    reader.EnsureEnd();
    return changes;
  }

  /// <summary>A key an intent names, read from its bytes: a composite key, which a records key never is empty.</summary>
  /// <exception cref="InvalidDataException">The bytes are not a records key.</exception>
  static byte[] KeyOf(ReadOnlyMemory<byte> bytes)
      => bytes.Length > 0 && Composite.CompositeKey.IsValid(bytes.Span)
          ? bytes.ToArray()
          : throw new InvalidDataException("An intent names no key.");
}
