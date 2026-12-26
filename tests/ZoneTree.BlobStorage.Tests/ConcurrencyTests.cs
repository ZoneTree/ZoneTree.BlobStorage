using ZoneTree.Composite;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class ConcurrencyTests
{
  static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("concurrent-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task NativeKeyLockOrdersMutationsWhileOtherKeysAndContainersProgress()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var left = await host.Storage.CreateContainerAsync("left");
    var right = await host.Storage.CreateContainerAsync("right");
    await left.UploadAsync("item", new byte[7]);
    var store = host.Store("left");
    var key = CompositeKey.Create(store.Id, BlobKeys.Blob, "item");
    Task<bool> deletion;
    using (await host.Database.Metadata.Tree.LockAsync(key))
    {
      deletion = store.Writes.DeleteAsync("item", null, default);
      Assert.That(deletion.IsCompleted, Is.False);
      using var cancel = new CancellationTokenSource(Timeout);
      var rename = store.Moves.RenameAsync("item", "other", null, null, null, cancel.Token);
      Assert.That(rename.IsCompleted, Is.False);
      await cancel.CancelAsync();
      await Assert.CatchAsync<OperationCanceledException>(() => rename.WaitAsync(Timeout));

      var archived = BlobKeys.OfVersion("item", DateTime.UtcNow.Ticks, Guid.NewGuid());
      using var stop = new CancellationTokenSource(Timeout);
      var version = store.Core.Records.LockAsync(archived, stop.Token).AsTask();
      Assert.That(version.IsCompleted, Is.False);
      await stop.CancelAsync();
      await Assert.CatchAsync<OperationCanceledException>(() => version.WaitAsync(Timeout));

      await Task.WhenAll(left.UploadAsync("other", new byte[9000]), right.UploadAsync("item", new byte[9000])).WaitAsync(Timeout);
      Assert.That((await left.GetPropertiesAsync("item")).Size, Is.EqualTo(7));
      Assert.That(deletion.IsCompleted, Is.False);
    }
    Assert.That(await deletion.WaitAsync(Timeout), Is.True);
    Assert.That((await right.GetPropertiesAsync("item")).Size, Is.EqualTo(9000));
    Assert.That((await left.GetPropertiesAsync("other")).Size, Is.EqualTo(9000));
  }

  [Test]
  public async Task OpposingRenamesTakeBothKeysInTheSameOrder()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", new byte[7]);
    await files.UploadAsync("b", new byte[11]);
    var store = host.Store("files");
    Task<BlobProperties> first;
    Task<BlobProperties> second;
    using (await store.Core.Records.LockAsync(BlobKeys.OfBlob("a")))
    {
      first = store.Moves.RenameAsync("a", "b", null, null, null, default);
      second = store.Moves.RenameAsync("b", "a", null, null, null, default);
      Assert.That(first.IsCompleted || second.IsCompleted, Is.False);
    }
    var moved = await Task.WhenAll(first, second).WaitAsync(Timeout);
    Assert.That(moved[0].Size, Is.EqualTo(moved[1].Size));
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    var remaining = (await files.ListAsync()).Blobs.Single();
    Assert.That(remaining.Size, Is.EqualTo(moved[0].Size));
  }

  [Test]
  public async Task CatalogWriterDoesNotBlockExistingContainersOrPublishPartialChanges()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var id = host.Store("files").Id;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var writing = Task.Run(() => host.Database.UpdateAsync(id, item =>
    {
      entered.SetResult();
      if (!release.Wait(Timeout + Timeout))
        throw new TimeoutException();
      return item with { Settings = item.Settings with { Versioning = true } };
    }, default));
    try
    {
      await entered.Task.WaitAsync(Timeout);
      var same = await host.Storage.GetOrCreateContainerAsync("files").WaitAsync(Timeout);
      await same.UploadAsync("first", new byte[9000]).WaitAsync(Timeout);
      Assert.That((await files.GetPropertiesAsync("first")).Size, Is.EqualTo(9000));
      Assert.That(await host.Storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "files" }));
      Assert.That(host.Database.Get(id).Settings.Versioning, Is.False);
    }
    finally
    {
      release.Set();
      await writing.WaitAsync(Timeout);
    }
    Assert.That(host.Database.Get("files").Settings.Versioning, Is.True);
  }

  [Test]
  public async Task CopyPinsItsSourceAndDoesNotDelayAnotherDrop()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var source = await host.Storage.CreateContainerAsync("source");
    await host.Storage.CreateContainerAsync("target");
    var other = await host.Storage.CreateContainerAsync("other");
    await source.UploadAsync("key", "original"u8.ToArray());
    await other.UploadAsync("key", new byte[9000]);
    var old = host.Store("source");
    var independent = host.Store("other");
    var target = host.Store("target");
    await using var session = new BlobSession(ZoneTreeBlobUser.Create("admin", "test-password", true), 1);
    Task<BlobProperties> copying;
    using (await target.Core.Records.LockAsync(BlobKeys.OfBlob("copy")))
    {
      copying = target.Copies.CopyAsync(session, "source", "key", null, null, "copy", null, default);
      Assert.That(copying.IsCompleted, Is.False);
      Assert.That(await host.Storage.DeleteContainerAsync("source"), Is.True);
      var replacement = await host.Storage.CreateContainerAsync("source");
      await replacement.UploadAsync("key", "replacement"u8.ToArray());
      Assert.That(await host.Storage.DeleteContainerAsync("other"), Is.True);
      await TestServer.WaitUntilAsync(() => !host.Database.Metadata.Tree.ContainsKey(BlobMetadata.ContainerKey(independent.Id)));
      Assert.That(old.Drained.IsCompleted, Is.False);
      Assert.That(old.TryAcquire(), Is.Null);
      Assert.That(old.Core.Records.TryGet(BlobKeys.OfBlob("key"), out _), Is.True);
    }
    Assert.That((await copying.WaitAsync(Timeout)).Size, Is.EqualTo(8));
    await old.Drained.WaitAsync(Timeout);
    await TestServer.WaitUntilAsync(() => !host.Database.Metadata.Tree.ContainsKey(BlobMetadata.ContainerKey(old.Id)));
    Assert.That(host.Store("source").Id, Is.GreaterThan(old.Id));
  }

  [Test]
  public async Task ConcurrentContainerCreationAndFirstVolumeWritesSurviveRestart()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    const int containers = 4;
    const int writes = 32;
    var payloads = Enumerable.Range(0, writes).Select(i => Enumerable.Repeat((byte)i, 9000 + i).ToArray()).ToArray();
    await Task.WhenAll(Enumerable.Range(0, writes).Select(async i =>
    {
      var container = await host.Storage.GetOrCreateContainerAsync("files" + i % containers);
      await container.UploadAsync("item" + i, payloads[i]);
    })).WaitAsync(Timeout);
    Assert.That(await host.Storage.GetContainerNamesAsync(), Has.Length.EqualTo(containers));
    await host.RestartAsync();
    await Task.WhenAll(Enumerable.Range(0, writes).Select(async i =>
    {
      var container = await host.Storage.GetContainerAsync("files" + i % containers);
      await using var download = await container.DownloadAsync("item" + i);
      using var received = new MemoryStream();
      await download.Content.CopyToAsync(received);
      Assert.That(received.ToArray(), Is.EqualTo(payloads[i]));
    })).WaitAsync(Timeout);
  }

  [Test]
  public async Task BackupHoldsDroppedVolumesThroughShutdown()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("data", new byte[9000]);
    var store = host.Store("files");
    var path = host.ContainerDirectory("files");
    Task stopping;
    using (var backup = new BackupSource(store))
    {
      backup.Capture();
      Assert.That(await host.Storage.DeleteContainerAsync("files"), Is.True);
      stopping = host.StopAsync();
      Assert.That(store.Drained.IsCompleted, Is.False);
      Assert.That(stopping.IsCompleted, Is.False);
      var file = backup.Files.Single();
      Assert.That(new FileInfo(Path.Combine(path, BlobVolume.FileName(file.Number))).Length, Is.GreaterThanOrEqualTo(file.Length));
    }
    await stopping.WaitAsync(Timeout);
    Assert.That(Directory.Exists(path), Is.False);
    await host.StartAgainAsync();
    Assert.That(await host.Storage.GetContainerNamesAsync(), Is.Empty);
  }
}
