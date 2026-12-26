using ZoneTree.BlobStorage.Server.Daemon;
using ZoneTree.Composite;
using ZoneTree.Options;

namespace ZoneTree.BlobStorage.Server.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SharedMetadataTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("shared-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task IdenticalLocalKeysAndIntentsAreIsolatedAcrossWalSegments()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var tree = host.Database.Metadata.Tree;
    Assert.That(tree.Maintenance.CloneOptions().WriteAheadLogOptions.Mode, Is.EqualTo(WriteAheadLogMode.Shared));
    var left = await host.Storage.CreateContainerAsync("left");
    var right = await host.Storage.CreateContainerAsync("right");
    await left.UploadAsync("a", "left"u8.ToArray());
    await right.UploadAsync("a", "right"u8.ToArray());
    await right.UploadAsync("z", "last"u8.ToArray());
    var key = BlobKeys.OfBlob("a");
    var leftRows = host.Store("left").Core.Records;
    var rightRows = host.Store("right").Core.Records;
    Assert.That(leftRows.TryGet(key, out var first), Is.True);
    Assert.That(rightRows.TryGet(key, out var second), Is.True);
    Assert.That(tree.TryGet(CompositeKey.Create(host.Store("left").Id, BlobKeys.Blob, "a"), out var physical), Is.True);
    Assert.That(physical, Is.EqualTo(first));
    Assert.That(second, Is.Not.EqualTo(first));
    var intent = BlobKeys.OfIntent(1);
    leftRows.Upsert(intent, BlobChanges.EncodeIntent([(key, null)]));
    rightRows.Upsert(intent, BlobChanges.EncodeIntent([(key, second)]));
    tree.Maintenance.MoveMutableSegmentForward();
    rightRows.Delete(key);
    await rightRows.SyncWalAsync();
    await host.RestartAsync();
    Assert.That((await (await host.Storage.GetContainerAsync("left")).ListAsync()).Blobs, Is.Empty);
    right = await host.Storage.GetContainerAsync("right");
    Assert.That((await right.ListAsync()).Blobs.Select(b => b.Name), Is.EqualTo(new[] { "a", "z" }));
    Assert.That(host.Store("right").Core.Records.TryGet(key, out var restored), Is.True);
    Assert.That(restored, Is.EqualTo(second));
    Assert.That(Directory.Exists(Path.Combine(root.FullName, "records")), Is.False);
    Assert.That(File.Exists(Path.Combine(root.FullName, "catalog")), Is.False);
  }

  [Test]
  public async Task DropReclaimsOnlyItsPrefixAndStartupFinishesAnInterruptedDrop()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var retained = await host.Storage.CreateContainerAsync("other");
    await files.UploadAsync("shared", new byte[9000]);
    await retained.UploadAsync("shared", new byte[9000]);
    var id = host.Store("files").Id;
    var path = host.ContainerDirectory("files");
    var rows = host.Store("files").Core.Records;
    for (var i = 0; i < 2048; ++i)
      rows.Upsert(BlobKeys.OfBlob("key" + i), [1]);
    host.Database.Metadata.Tree.Maintenance.MoveMutableSegmentForward();
    BlobContainerStore.Lease newer;
    using (host.Store("files").Acquire())
    {
      Assert.That(await host.Storage.DeleteContainerAsync("files"), Is.True);
      await host.Storage.CreateContainerAsync("files");
      Assert.That(Directory.Exists(path), Is.True, "An older request may still need the old volumes.");
      newer = host.Store("files").Acquire();
    }
    var next = host.Store("files").Id;
    using (newer)
    {
      Assert.That(next, Is.GreaterThan(id));
      await TestServer.WaitUntilAsync(() => !host.Database.Metadata.Tree.ContainsKey(BlobMetadata.ContainerKey(id)));
    }
    using (var removed = rows.CreateIterator())
      Assert.That(removed.Next(), Is.False);
    Assert.That(Directory.Exists(path), Is.False);
    files = await host.Storage.GetContainerAsync("files");
    await files.UploadAsync("shared", new byte[9000]);
    host.Database.Metadata.Drop(next);
    await host.Database.Metadata.SyncAsync();
    await host.RestartAsync();
    await TestServer.WaitUntilAsync(() => !host.Database.Metadata.Tree.ContainsKey(BlobMetadata.ContainerKey(next)));
    Assert.That(await host.Storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "other" }));
    await host.Storage.CreateContainerAsync("files");
    Assert.That(host.Store("files").Id, Is.GreaterThan(next));
    retained = await host.Storage.GetContainerAsync("other");
    Assert.That((await retained.GetPropertiesAsync("shared")).Size, Is.EqualTo(9000));
  }

  [Test]
  public async Task SnapshotOmitsCredentialsAndExcludedDataAndRejectsDamage()
  {
    var source = Path.Combine(root.FullName, "data");
    var user = ZoneTreeBlobUser.Create("backup-admin", "unpublished-test-password", isAdmin: true);
    var excluded = Guid.NewGuid().ToByteArray();
    await using var host = await TestServer.StartAsync(source);
    await host.Database.Metadata.SetUserAsync(user);
    var a = await host.Storage.CreateContainerAsync("a");
    var b = await host.Storage.CreateContainerAsync("b", new() { ExcludedFromBackups = true });
    var c = await host.Storage.CreateContainerAsync("c");
    await a.UploadAsync("a", "one"u8.ToArray());
    await b.UploadAsync("a", excluded);
    await c.UploadAsync("a", "twice"u8.ToArray());
    await host.Storage.Backups.CreateAsync("safe");
    var backup = Path.Combine(source, "backups");
    var location = BlobBackupLocation.InDirectory(backup);
    foreach (var file in Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories))
    {
      var contents = File.ReadAllBytes(file);
      Assert.That(contents.AsSpan().IndexOf(user.StoredKey.Span), Is.EqualTo(-1));
      Assert.That(contents.AsSpan().IndexOf(user.ServerKey.Span), Is.EqualTo(-1));
      Assert.That(contents.AsSpan().IndexOf(excluded), Is.EqualTo(-1));
    }
    var target = Path.Combine(root.FullName, "copy");
    await location.RestoreAsync("safe", target);
    await using (var copy = await TestServer.StartAsync(target))
    {
      Assert.That(copy.Database.Metadata.ReadUsers(), Is.Empty);
      Assert.That(copy.Store("a").Statistics().Bytes, Is.EqualTo(3));
      Assert.That(copy.Store("b").Statistics().Bytes, Is.Zero);
      Assert.That(copy.Store("c").Statistics().Bytes, Is.EqualTo(5));
    }
    var snapshot = Directory.EnumerateFiles(Path.Combine(backup, "records"), "*", SearchOption.AllDirectories).First();
    var bytes = File.ReadAllBytes(snapshot);
    bytes[^1] ^= 1;
    File.WriteAllBytes(snapshot, bytes);
    var damaged = Path.Combine(root.FullName, "damaged");
    await Assert.ThrowsAsync<InvalidDataException>(() => location.RestoreAsync("safe", damaged));
    Assert.That(Directory.Exists(damaged), Is.False);
  }

  [Test]
  public async Task DaemonUpdatesCredentialsWithoutLosingGrantsOrWritingJsonLogins()
  {
    var data = new DataRoot(root.FullName);
    var admin = ZoneTreeBlobUser.Create("admin", "test-password", true, true);
    using (data.Lock())
      await data.InitializeAsync(new DaemonConfig(), admin);
    Assert.That(File.Exists(Path.Combine(root.FullName, "users.json")), Is.False);
    Assert.That(File.ReadAllText(data.ConfigFile), Does.Not.Contain("test-password"));
    Assert.That(await Cli.RunAsync(["user", "--data", data.Root, "--user", "admin"],
        name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "changed-password" : null, default), Is.Zero);
    using var reopened = await BlobMetadata.OpenAsync(data.Data, true);
    var changed = reopened.ReadUsers().Single();
    Assert.That(changed.StoredKey.ToArray(), Is.Not.EqualTo(admin.StoredKey.ToArray()));
    Assert.That(changed.IsAdmin && changed.CanCreate, Is.True);
  }

  [Test]
  public async Task OfflineRecoveryAlsoOpensEmbeddedStorageWithoutDaemonConfiguration()
  {
    var data = new DataRoot(root.FullName);
    var admin = ZoneTreeBlobUser.Create("admin", "test-password", true);
    await ZoneTreeBlobServer.InitializeAsync(data.Data, admin, default);
    Assert.That(await Cli.RunAsync(["user", "--data", data.Root, "--user", "admin"],
        name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "changed-password" : null, default), Is.Zero);
    using var metadata = await BlobMetadata.OpenAsync(data.Data, true);
    Assert.That(metadata.ReadUsers().Single().StoredKey.ToArray(), Is.Not.EqualTo(admin.StoredKey.ToArray()));
    Assert.That(File.Exists(data.ConfigFile), Is.False);
  }

  [Test]
  public async Task ReopeningWaitsForATransientWalTailLockButNotForAnotherServer()
  {
    using (var metadata = await BlobMetadata.OpenAsync(root.FullName))
    {
      await metadata.SyncAsync();
      await Assert.ThrowsAsync<IOException>(() => BlobMetadata.OpenAsync(root.FullName, true));
    }
    var tail = Directory.EnumerateFiles(root.FullName, "*.wal.tail", SearchOption.AllDirectories).Single();
    using var pin = File.Open(tail, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    var release = Task.Run(async () =>
    {
      await Task.Delay(25);
      pin.Dispose();
    });
    using var reopened = await BlobMetadata.OpenAsync(root.FullName, true);
    await release;
    Assert.That(reopened.Last, Is.Zero);
  }

  [Test]
  public async Task MissingMetadataDoesNotInitializeOverExistingData()
  {
    var path = Path.Combine(root.FullName, "unrecognized");
    File.WriteAllText(path, "preserve");
    await Assert.ThrowsAsync<InvalidDataException>(() => BlobMetadata.OpenAsync(root.FullName));
    Assert.That(File.ReadAllText(path), Is.EqualTo("preserve"));
    Assert.That(Directory.Exists(Path.Combine(root.FullName, BlobMetadata.DirectoryName)), Is.False);
  }
}
