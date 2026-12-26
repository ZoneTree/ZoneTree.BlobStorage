using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Composite;
using ZoneTree.Threading;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A container's view of the shared metadata tree. Only the tree sees the leading ID.
/// Intents, continuation tokens and extent headers keep their original, container-local keys.
/// </summary>
/// <remarks>
/// A write that fails may have been stored, as the tree takes it before its journal does. So its error is never one that
/// <see cref="WireErrors.IsRefusal"/> takes for a refusal, which says that nothing was.
/// </remarks>
internal sealed class BlobRecords
{
  readonly IZoneTree<byte[], byte[]> tree;
  readonly byte[] prefix;
  readonly Func<Task> sync;
  long changes;

  internal BlobRecords(IZoneTree<byte[], byte[]> tree, long container, Func<Task> sync)
  {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(container);
    this.tree = tree;
    this.sync = sync;
    prefix = CompositeKey.Create(container);
  }

  /// <summary>
  /// Rises after every write. Records read after the count hold every write it counts, so while it stays the same they do too.
  /// </summary>
  internal long Changes => Interlocked.Read(ref changes);

  byte[] Key(byte[] local) => [.. prefix, .. local];

  byte[][] Keys(byte[][] locals)
  {
    var keys = new byte[locals.Length][];
    for (var i = 0; i < keys.Length; ++i)
      keys[i] = Key(locals[i]);
    return keys;
  }

  internal bool TryGet(byte[] key, out byte[] value) => tree.TryGet(Key(key), out value);

  internal void Upsert(byte[] key, byte[] value)
  {
    try { tree.Upsert(Key(key), value); }
    catch (Exception error) when (WireErrors.IsRefusal(error)) { throw Failed(error); }
    finally { Interlocked.Increment(ref changes); }
  }

  internal void UpsertMany(byte[][] keys, byte[][] values)
  {
    try { tree.UpsertMany(Keys(keys), values); }
    catch (Exception error) when (WireErrors.IsRefusal(error)) { throw Failed(error); }
    finally { Interlocked.Increment(ref changes); }
  }

  internal void DeleteMany(byte[][] keys)
  {
    try { tree.ForceDeleteMany(Keys(keys)); }
    catch (Exception error) when (WireErrors.IsRefusal(error)) { throw Failed(error); }
    finally { Interlocked.Increment(ref changes); }
  }

  internal void Delete(byte[] key)
  {
    try { tree.ForceDelete(Key(key)); }
    catch (Exception error) when (WireErrors.IsRefusal(error)) { throw Failed(error); }
    finally { Interlocked.Increment(ref changes); }
  }

  static IOException Failed(Exception error) => new("A write of the metadata failed.", error);

  // Compaction of an archived version must coordinate with writes to its live name.
  internal ValueTask<HybridLockScope> LockAsync(byte[] key, CancellationToken token = default)
      => tree.LockAsync(Key(BlobKeys.LockOf(key)), token);

  internal ValueTask<HybridLockScope> LockManyAsync(byte[] first, byte[] second, CancellationToken token)
      => tree.LockManyAsync([Key(BlobKeys.LockOf(first)), Key(BlobKeys.LockOf(second))], token);

  /// <summary>Locks a key if nothing holds its lock, which other keys share. The thread that takes the lock releases it.</summary>
  internal bool TryLock(byte[] key, out HybridLockScope scope)
      => tree.TryLock(Key(BlobKeys.LockOf(key)), TimeSpan.Zero, out scope);

  internal Task SyncWalAsync() => sync();

  internal Cursor CreateIterator() => new(this, tree.CreateIterator(IteratorType.NoRefresh, contributeToTheBlockCache: false));

  internal sealed class Cursor(BlobRecords records, IZoneTreeIterator<byte[], byte[]> iterator) : IDisposable
  {
    bool positioned;

    /// <summary>The key at the cursor, without a copy of its own: who keeps it past the next move copies it.</summary>
    internal ReadOnlySpan<byte> CurrentKey => iterator.CurrentKey.AsSpan(records.prefix.Length);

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
      return iterator.Next() && iterator.CurrentKey.AsSpan().StartsWith(records.prefix);
    }

    public void Dispose() => iterator.Dispose();
  }
}
