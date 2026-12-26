using System.Buffers.Binary;
using System.IO.Hashing;
using ZoneTree.Composite;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A filtered export of one prefix. Copying physical segments would expose logins,
/// excluded containers and deleted records. The trailing checksum covers the ID,
/// lengths and every row, so truncation at a record boundary also fails restore.
/// </summary>
internal static class BlobSnapshot
{
  const int BufferSize = 128 * 1024;

  internal static void Write(string path, IZoneTreeIterator<byte[], byte[]> snapshot, long id, CancellationToken token)
  {
    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize);
    var hash = new XxHash3();
    Span<byte> header = stackalloc byte[8];
    BinaryPrimitives.WriteInt64LittleEndian(header, id);
    file.Write(header);
    hash.Append(header);
    var prefix = CompositeKey.Create(id);
    snapshot.Seek(prefix);
    while (snapshot.Next() && snapshot.CurrentKey.AsSpan().StartsWith(prefix))
    {
      token.ThrowIfCancellationRequested();
      var key = snapshot.CurrentKey.AsSpan(prefix.Length);
      // The backup copies and flushes the referenced volume bytes itself.
      if (BlobKeys.KindOf(key) == BlobKeys.Recovery)
        continue;
      var value = snapshot.CurrentValue;
      BinaryPrimitives.WriteInt32LittleEndian(header, key.Length);
      BinaryPrimitives.WriteInt32LittleEndian(header[4..], value.Length);
      file.Write(header);
      file.Write(key);
      file.Write(value);
      hash.Append(header);
      hash.Append(key);
      hash.Append(value);
    }
    BinaryPrimitives.WriteUInt64LittleEndian(header, hash.GetCurrentHashAsUInt64());
    file.Write(header);
    file.Flush(true);
  }

  internal static void Read(string path, IZoneTree<byte[], byte[]> tree, long id, CancellationToken token)
  {
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize);
    var hash = new XxHash3();
    Span<byte> header = stackalloc byte[8];
    var end = file.Length - header.Length;
    if (end < header.Length)
      throw new InvalidDataException("Truncated metadata snapshot.");
    file.ReadExactly(header);
    if (BinaryPrimitives.ReadInt64LittleEndian(header) != id)
      throw new InvalidDataException("Snapshot belongs to another container.");
    hash.Append(header);
    var prefix = CompositeKey.Create(id);
    while (file.Position < end)
    {
      token.ThrowIfCancellationRequested();
      file.ReadExactly(header);
      hash.Append(header);
      var keySize = BinaryPrimitives.ReadInt32LittleEndian(header);
      var valueSize = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
      if (keySize <= 0 || valueSize <= 0 || (long)keySize + valueSize > end - file.Position)
        throw new InvalidDataException("Invalid snapshot record length.");
      var key = new byte[checked(prefix.Length + keySize)];
      prefix.CopyTo(key, 0);
      var value = new byte[valueSize];
      file.ReadExactly(key.AsSpan(prefix.Length));
      file.ReadExactly(value);
      hash.Append(key.AsSpan(prefix.Length));
      hash.Append(value);
      tree.Upsert(key, value);
    }
    file.ReadExactly(header);
    if (BinaryPrimitives.ReadUInt64LittleEndian(header) != hash.GetCurrentHashAsUInt64())
      throw new InvalidDataException("Damaged metadata snapshot.");
  }
}
