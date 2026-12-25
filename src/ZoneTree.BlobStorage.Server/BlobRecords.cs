namespace ZoneTree.BlobStorage.Server;

/// <summary>Local metadata tree. The store syncs its WAL after the last key of each change.</summary>
internal sealed class BlobRecords : IDisposable
{
  internal IZoneTree<byte[], byte[]> Storage { get; }
  readonly IMaintainer maintainer;

  internal BlobRecords(string path, bool create)
  {
    var factory = new ZoneTreeFactory<byte[], byte[]>().SetDataDirectory(path);
    Storage = create ? factory.Create() : factory.Open();
    maintainer = Storage.CreateMaintainer();
  }

  internal bool TryGet(byte[] key, out byte[] value) => Storage.TryGet(key, out value);

  internal ValueTask UpsertValueAsync(byte[] key, byte[] value)
  {
    Storage.Upsert(key, value);
    return ValueTask.CompletedTask;
  }

  internal ValueTask DeleteKeyAsync(byte[] key)
  {
    Storage.ForceDelete(key);
    return ValueTask.CompletedTask;
  }

  internal Task SyncWalAsync(CancellationToken token = default) => Storage.SyncWalAsync(token);

  public void Dispose()
  {
    maintainer.Dispose();
    Storage.Dispose();
  }
}
