using System.Reflection;
using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Composite;
using ZoneTree.Logging;
using ZoneTree.Serializers;
using ZoneTree.Threading;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>
/// The metadata tree as a container's store sees it, with writes that a test can fail before or after the tree takes
/// them. A write of many records takes them one by one, as the interface's own does, so it can fail with some stored.
/// </summary>
internal sealed class FailingTree(IZoneTree<byte[], byte[]> tree, int prefix) : IZoneTree<byte[], byte[]>
{
  static readonly FieldInfo TreeOf = typeof(BlobRecords).GetField("tree", BindingFlags.Instance | BindingFlags.NonPublic);

  /// <summary>Runs before the tree takes a record, with its key in the container.</summary>
  internal Action<byte[]> BeforeUpsert { get; init; }

  /// <summary>Runs after the tree took a record.</summary>
  internal Action<byte[]> AfterUpsert { get; init; }

  /// <summary>Runs before the tree deletes a record, with its key in the container.</summary>
  internal Action<byte[]> BeforeDelete { get; init; }

  /// <summary>Runs after the tree deleted a record.</summary>
  internal Action<byte[]> AfterDelete { get; init; }

  /// <summary>Runs before a read of a record.</summary>
  internal Action BeforeRead { get; init; }

  /// <summary>
  /// Chooses the records, by their keys in the container, whose writes fail once the tree has them and before its
  /// journal does: reads find them, and a restart does not.
  /// </summary>
  internal Func<byte[], bool> LosesUpsert { get; init; }

  readonly Dictionary<string, byte[]> lost = [];

  /// <summary>How often a lock was tried without waiting for it.</summary>
  internal int LocksTried { get; private set; }

  /// <summary>Puts a failing tree under a store while a test's action runs, and returns it.</summary>
  internal static async Task<FailingTree> RunAsync(BlobContainerStore store, Func<Task> action, Action<byte[]> before = null, Action<byte[]> after = null,
      Action beforeRead = null, Func<byte[], bool> loses = null, Action<byte[]> beforeDelete = null, Action<byte[]> afterDelete = null)
  {
    var tree = (IZoneTree<byte[], byte[]>)TreeOf.GetValue(store.Core.Records);
    var failing = new FailingTree(tree, CompositeKey.Create(store.Id).Length)
    {
      BeforeUpsert = before, AfterUpsert = after, BeforeRead = beforeRead, LosesUpsert = loses,
      BeforeDelete = beforeDelete, AfterDelete = afterDelete
    };
    TreeOf.SetValue(store.Core.Records, failing);
    try
    {
      await action();
    }
    finally
    {
      TreeOf.SetValue(store.Core.Records, tree);
    }
    return failing;
  }

  public long Upsert(in byte[] key, in byte[] value)
  {
    BeforeUpsert?.Invoke(key[prefix..]);
    if (LosesUpsert?.Invoke(key[prefix..]) == true)
    {
      lost[Convert.ToHexString(key)] = value;
      throw new IOException("Injected");
    }
    var index = tree.Upsert(key, value);
    AfterUpsert?.Invoke(key[prefix..]);
    return index;
  }

  public bool TryLock(in byte[] key, TimeSpan timeout, out HybridLockScope scope)
  {
    ++LocksTried;
    return tree.TryLock(key, timeout, out scope);
  }

  public IRefComparer<byte[]> Comparer => tree.Comparer;
  public ISerializer<byte[]> KeySerializer => tree.KeySerializer;
  public ISerializer<byte[]> ValueSerializer => tree.ValueSerializer;
  public IZoneTreeMaintenance<byte[], byte[]> Maintenance => tree.Maintenance;
  public IZoneTreeLogger Logger => tree.Logger;
  public bool IsReadOnly { get => tree.IsReadOnly; set => tree.IsReadOnly = value; }
  public bool ContainsKey(in byte[] key) => tree.ContainsKey(key);
  public bool TryGet(in byte[] key, out byte[] value)
  {
    BeforeRead?.Invoke();
    return lost.TryGetValue(Convert.ToHexString(key), out value) || tree.TryGet(key, out value);
  }
  public void VisitSegments<TVisitor>(in byte[] key, ref TVisitor visitor) where TVisitor : struct, ISegmentRecordVisitor<byte[], byte[]>
      => tree.VisitSegments(key, ref visitor);
  public bool TryAdd(in byte[] key, in byte[] value, out long opIndex) => tree.TryAdd(key, value, out opIndex);
  public bool TryGetAndUpdate(in byte[] key, out byte[] value, ValueUpdaterDelegate<byte[]> valueUpdater, out long opIndex)
      => tree.TryGetAndUpdate(key, out value, valueUpdater, out opIndex);
  public long Upsert(in byte[] key, GetValueDelegate<byte[], byte[]> valueGetter) => tree.Upsert(key, valueGetter);
  public bool TryDelete(in byte[] key, out long opIndex) => tree.TryDelete(key, out opIndex);
  public long ForceDelete(in byte[] key)
  {
    BeforeDelete?.Invoke(key[prefix..]);
    var index = tree.ForceDelete(key);
    AfterDelete?.Invoke(key[prefix..]);
    return index;
  }
  public HybridLockScope Lock(in byte[] key) => tree.Lock(key);
  public HybridLockScope LockMany(params ReadOnlySpan<byte[]> keys) => tree.LockMany(keys);
  public HybridLockScope LockMany(params byte[][] keys) => tree.LockMany(keys);
  public ValueTask<HybridLockScope> LockAsync(byte[] key, CancellationToken cancellationToken = default) => tree.LockAsync(key, cancellationToken);
  public ValueTask<HybridLockScope> LockManyAsync(ReadOnlySpan<byte[]> keys, CancellationToken cancellationToken = default)
      => tree.LockManyAsync(keys, cancellationToken);
  public ValueTask<HybridLockScope> LockManyAsync(byte[][] keys, CancellationToken cancellationToken = default)
      => tree.LockManyAsync(keys, cancellationToken);
  public ValueTask<HybridLockScope> LockManyAsync(IEnumerable<byte[]> keys, CancellationToken cancellationToken = default)
      => tree.LockManyAsync(keys, cancellationToken);
  public long Count() => tree.Count();
  public long CountFullScan() => tree.CountFullScan();
  public IZoneTreeIterator<byte[], byte[]> CreateIterator(IteratorType iteratorType = IteratorType.AutoRefresh, bool includeDeletedRecords = false,
      bool contributeToTheBlockCache = true) => tree.CreateIterator(iteratorType, includeDeletedRecords, contributeToTheBlockCache);
  public IZoneTreeIterator<byte[], byte[]> CreateIterator(IteratorType iteratorType, bool includeDeletedRecords, bool contributeToTheBlockCache,
      int diskSegmentPrefetchSize) => tree.CreateIterator(iteratorType, includeDeletedRecords, contributeToTheBlockCache, diskSegmentPrefetchSize);
  public IZoneTreeIterator<byte[], byte[]> CreateIterator(IteratorOptions iteratorOptions) => tree.CreateIterator(iteratorOptions);
  public IZoneTreeIterator<byte[], byte[]> CreateReverseIterator(IteratorType iteratorType = IteratorType.AutoRefresh,
      bool includeDeletedRecords = false, bool contributeToTheBlockCache = true)
      => tree.CreateReverseIterator(iteratorType, includeDeletedRecords, contributeToTheBlockCache);
  public IZoneTreeIterator<byte[], byte[]> CreateReverseIterator(IteratorType iteratorType, bool includeDeletedRecords,
      bool contributeToTheBlockCache, int diskSegmentPrefetchSize)
      => tree.CreateReverseIterator(iteratorType, includeDeletedRecords, contributeToTheBlockCache, diskSegmentPrefetchSize);
  public IZoneTreeIterator<byte[], byte[]> CreateReverseIterator(IteratorOptions iteratorOptions) => tree.CreateReverseIterator(iteratorOptions);
  public Task SyncWalAsync(CancellationToken cancellationToken = default) => tree.SyncWalAsync(cancellationToken);
  public IMaintainer CreateMaintainer() => tree.CreateMaintainer();
  public void Dispose() => tree.Dispose();
}
