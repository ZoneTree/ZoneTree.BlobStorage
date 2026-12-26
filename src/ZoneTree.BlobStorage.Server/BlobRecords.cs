using ZoneTree.Composite;
using ZoneTree.Threading;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A container's view of the shared metadata tree. Only the tree sees the leading ID.
/// Intents, continuation tokens and extent headers keep their original, container-local keys.
/// </summary>
internal sealed class BlobRecords
{
  readonly IZoneTree<byte[], byte[]> tree;
  readonly byte[] prefix;

  internal BlobRecords(IZoneTree<byte[], byte[]> tree, long container)
  {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(container);
    this.tree = tree;
    prefix = CompositeKey.Create(container);
  }

  byte[] Key(byte[] local) => [.. prefix, .. local];

  internal bool TryGet(byte[] key, out byte[] value) => tree.TryGet(Key(key), out value);

  internal void Upsert(byte[] key, byte[] value) => tree.Upsert(Key(key), value);

  internal void UpsertMany(byte[][] keys, byte[][] values)
      => tree.UpsertMany(Array.ConvertAll(keys, Key), values);

  internal void DeleteMany(byte[][] keys) => tree.ForceDeleteMany(Array.ConvertAll(keys, Key));

  internal void Delete(byte[] key) => tree.ForceDelete(Key(key));

  // Compaction of an archived version must coordinate with writes to its live name.
  internal ValueTask<HybridLockScope> LockAsync(byte[] key, CancellationToken token = default)
      => tree.LockAsync(Key(BlobKeys.LockOf(key)), token);

  internal ValueTask<HybridLockScope> LockManyAsync(byte[] first, byte[] second, CancellationToken token)
      => tree.LockManyAsync([Key(BlobKeys.LockOf(first)), Key(BlobKeys.LockOf(second))], token);

  /// <summary>Locks a key if nothing holds its lock, which other keys share. The thread that takes the lock releases it.</summary>
  internal bool TryLock(byte[] key, out HybridLockScope scope)
      => tree.TryLock(Key(BlobKeys.LockOf(key)), TimeSpan.Zero, out scope);

  internal Task SyncWalAsync(CancellationToken token = default) => tree.SyncWalAsync(token);

  internal Cursor CreateIterator() => new(this, tree.CreateIterator(IteratorType.NoRefresh, contributeToTheBlockCache: false));

  internal sealed class Cursor(BlobRecords records, IZoneTreeIterator<byte[], byte[]> iterator) : IDisposable
  {
    bool positioned;
    internal byte[] CurrentKey { get; private set; }
    internal byte[] CurrentValue => iterator.CurrentValue;

    internal void Seek(byte[] key)
    {
      iterator.Seek(records.Key(key));
      positioned = true;
    }

    internal bool Next()
    {
      if (!positioned)
      {
        iterator.Seek(records.prefix);
        positioned = true;
      }
      if (!iterator.Next() || !iterator.CurrentKey.AsSpan().StartsWith(records.prefix))
        return false;
      CurrentKey = iterator.CurrentKey[records.prefix.Length..];
      return true;
    }

    public void Dispose() => iterator.Dispose();
  }
}
