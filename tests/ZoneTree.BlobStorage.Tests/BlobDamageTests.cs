using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>
/// Records that cannot be read: the server opens, logs each, serves everything else, and deletes nothing such a record
/// may own until it is deleted or overwritten.
/// </summary>
/// <remarks>The tests mostly wait for leases to end, each on a server of its own, so they run at the same time.</remarks>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class BlobDamageTests
{
  const int KiB = 1024;
  const int MiB = 1024 * KiB;
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("damage-");

  [TearDown]
  public void Delete() => root.Delete(true);

  sealed class Log : IZoneTreeLogger
  {
    readonly List<string> messages = [];
    public ZoneTreeLogLevel Level { get; set; } = ZoneTreeLogLevel.Warning;
    public bool IsEnabled(ZoneTreeLogLevel level) => level != ZoneTreeLogLevel.None && level >= Level;
    void IZoneTreeLogger.Log(ZoneTreeLogLevel level, string message, Exception exception)
    {
      lock (messages)
        messages.Add(message);
    }

    internal int Count(string text)
    {
      lock (messages)
        return messages.Count(message => message.Contains(text));
    }
  }

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static async Task<byte[]> ReadAsync(BlobDownload opened)
  {
    await using var download = opened;
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    return memory.ToArray();
  }

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name) => await ReadAsync(await container.DownloadAsync(name));

  static BlobStorageOptions SmallVolumes(TimeSpan? stageLifetime = null) => new()
  {
    CompactionInterval = TimeSpan.FromHours(1),
    DownloadLease = TestServer.TestLease,
    VolumeSize = BlobStorageOptions.MinimumVolumeSize,
    CompactionThreshold = 0.05,
    StageLifetime = stageLifetime ?? TimeSpan.FromDays(1)
  };

  /// <summary>Changes a record of a stopped server, null to delete it, and returns what it was.</summary>
  /// <param name="key">The record's key in the whole tree.</param>
  /// <param name="value">The new value.</param>
  /// <param name="crashed">Whether the next start counts the records, as after a crash.</param>
  async Task<byte[]> WriteAsync(byte[] key, byte[] value, bool crashed = false)
  {
    using var metadata = await BlobMetadata.OpenAsync(root.FullName, requireExisting: true, SmallVolumes(), new Log());
    Assert.That(metadata.Tree.TryGet(key, out var old), Is.True);
    old = old.ToArray();
    if (value == null)
      metadata.Tree.ForceDelete(key);
    else
      metadata.Tree.Upsert(key, value);
    if (crashed)
      await metadata.TakeTotalsAsync();
    await metadata.SyncAsync();
    return old;
  }

  static readonly byte[] Garbage = [250, 1, 2, 3];

  static byte[] KeyIn(long container, byte[] local) => [.. Composite.CompositeKey.Create(container), .. local];

  static async Task RunRoundsAsync(TestServer host)
  {
    // The first round retires what nothing uses, the one after the lease deletes it.
    for (var round = 0; round < 2; ++round)
    {
      await Task.Delay(TestServer.TestLease * 1.1);
      await host.RunRoundsAsync();
    }
  }

  [Test]
  public async Task ADamagedBlobFailsItsOwnReadsAndNothingElse([Values] bool crashed, [Values] bool overwrite)
  {
    var log = new Log();
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: log);
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions { Versioning = true });
    await files.UploadAsync("a", Bytes(100 * KiB, 1));
    var first = await files.UploadAsync("bad", Bytes(100 * KiB, 2));
    await files.UploadAsync("bad", Bytes(100 * KiB, 3));
    await files.UploadAsync("z", Bytes(KiB, 4));
    var id = host.Store("files").Id;
    await host.StopAsync();
    await WriteAsync(KeyIn(id, BlobKeys.OfBlob("bad")), Garbage, crashed);

    await host.StartAgainAsync();
    Assert.That(host.Store("files").CountedRecords, Is.EqualTo(crashed));
    files = await host.Storage.GetContainerAsync("files");
    for (var attempt = 0; attempt < 2; ++attempt)
    {
      await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "bad"));
      await Assert.ThrowsAsync<BlobCorruptionException>(() => files.GetPropertiesAsync("bad"));
      Assert.That((await files.ListAsync()).Blobs.Select(blob => blob.Name), Is.EqualTo(new[] { "a", "z" }));
    }
    Assert.That(log.Count("blob 'bad'"), Is.EqualTo(1));
    Assert.That(await ReadAsync(files, "a"), Is.EqualTo(Bytes(100 * KiB, 1)));
    Assert.That(await ReadAsync(files, "z"), Is.EqualTo(Bytes(KiB, 4)));
    var names = new List<string>();
    await foreach (var version in files.EnumerateVersionsAsync())
      names.Add(version.Name);
    Assert.That(names, Is.EqualTo(new[] { "a", "bad", "z" }));
    // The version before it still reads.
    Assert.That(await ReadAsync(await files.DownloadAsync("bad", new BlobDownloadOptions { VersionTag = first.VersionTag })), Is.EqualTo(Bytes(100 * KiB, 2)));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(3));

    if (overwrite)
    {
      await files.UploadAsync("bad", Bytes(KiB, 5));
      Assert.That(await ReadAsync(files, "bad"), Is.EqualTo(Bytes(KiB, 5)));
    }
    else
      Assert.That(await files.DeleteAsync("bad"), Is.True);
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(overwrite ? 3 : 2));
    Assert.That(host.Store("files").Core.Damage.HoldsVolumes, Is.False);

    // A damaged record never makes a clean restart count.
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
    files = await host.Storage.GetContainerAsync("files");
    Assert.That(await ReadAsync(files, "a"), Is.EqualTo(Bytes(100 * KiB, 1)));
  }

  public enum Owner { Extents, Parts, Appends, Version, Part }

  /// <summary>A damaged record may come back, as from a decoder that is fixed: nothing it owns may be gone by then.</summary>
  [Test]
  public async Task WhatADamagedRecordMayOwnStaysAndGoesOnceTheRecordDoes([Values] Owner owner, [Values] bool repaired)
  {
    var log = new Log();
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: log);
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions { Versioning = owner == Owner.Version });
    var id = host.Store("files").Id;
    await files.UploadAsync("early", Bytes(MiB, 1));
    var content = Bytes(3 * MiB, 2);
    string tag = null;
    switch (owner)
    {
      case Owner.Parts or Owner.Part:
        var upload = await files.BeginUploadAsync("owner");
        await upload.UploadPartAsync(1, content.AsMemory(0, MiB));
        await upload.UploadPartAsync(2, content.AsMemory(MiB));
        await upload.CompleteAsync();
        break;
      case Owner.Appends:
        await files.AppendAsync("owner", content.AsMemory(0, MiB));
        await files.AppendAsync("owner", content.AsMemory(MiB));
        break;
      default:
        tag = (await files.UploadAsync("owner", content)).VersionTag;
        break;
    }
    if (owner == Owner.Version)
      await files.UploadAsync("owner", Bytes(KiB, 3));
    var records = host.Store("files").Core.Records;
    var local = owner switch
    {
      Owner.Version => host.Store("files").Versions.Find("owner", tag).Value.Key,
      Owner.Part => BlobKeys.OfPart(host.Store("files").Core.Find(BlobKeys.OfBlob("owner")).WriteId, 2),
      _ => BlobKeys.OfBlob("owner")
    };
    Assert.That(records.TryGet(local, out _), Is.True);
    await host.StopAsync();
    // The volume was still open, and the damaged record is the one that reaches its end.
    var original = await WriteAsync(KeyIn(id, local), Garbage, crashed: true);

    await host.StartAgainAsync();
    var damage = host.Store("files").Core.Damage;
    Assert.That(host.Store("files").CountedRecords, Is.True);
    Assert.That((damage.HoldsVolumes, damage.HoldsParts), Is.EqualTo((true, owner != Owner.Part)));
    files = await host.Storage.GetContainerAsync("files");
    await files.UploadAsync("later", Bytes(MiB, 4));
    await files.DeleteAsync("early");
    await RunRoundsAsync(host);

    // The hold outlives a clean restart, which reads no blob records.
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
    Assert.That(host.Store("files").Core.Damage.HoldsVolumes, Is.True);
    await RunRoundsAsync(host);
    files = await host.Storage.GetContainerAsync("files");
    Assert.That(await ReadAsync(files, "later"), Is.EqualTo(Bytes(MiB, 4)));

    if (repaired)
    {
      await host.StopAsync();
      await WriteAsync(KeyIn(id, local), original, crashed: true);
      await host.StartAgainAsync();
      files = await host.Storage.GetContainerAsync("files");
      Assert.That(host.Store("files").Core.Damage.HoldsVolumes, Is.False);
      var options = owner == Owner.Version ? new BlobDownloadOptions { VersionTag = tag } : null;
      Assert.That(await ReadAsync(await files.DownloadAsync("owner", options)), Is.EqualTo(content));
      await RunRoundsAsync(host);
      Assert.That(await ReadAsync(await files.DownloadAsync("owner", options)), Is.EqualTo(content));
      return;
    }

    if (owner == Owner.Version)
      Assert.That(await files.DeleteVersionAsync("owner", tag), Is.True);
    else
      Assert.That(await files.DeleteAsync("owner"), Is.True);
    await RunRoundsAsync(host);
    var core = host.Store("files").Core;
    Assert.That(core.Damage.HoldsVolumes, Is.False);
    Assert.That(core.Orphans, Is.Empty);
    // With versions, the deleted "early" keeps its bytes. The owner's 3 MiB went.
    Assert.That(core.Volumes.StoredBytes(), Is.LessThan(3 * MiB));
    using (var parts = core.Records.CreateIterator())
    {
      parts.Seek(BlobKeys.EveryPart.Lower);
      Assert.That(parts.Next() && BlobKeys.EveryPart.Contains(parts.CurrentKey), Is.False);
    }
    Assert.That(await ReadAsync(files, "later"), Is.EqualTo(Bytes(MiB, 4)));
  }

  [Test]
  public async Task AVolumeWithoutAUsableRecordIsRebuiltFromItsFile([Values] bool crashed, [Values] bool missing)
  {
    var log = new Log();
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: log);
    var files = await host.Storage.CreateContainerAsync("files");
    var contents = Enumerable.Range(0, 12).Select(index => Bytes(MiB, index)).ToArray();
    for (var index = 0; index < contents.Length; ++index)
      await files.UploadAsync($"b{index}", contents[index]);
    var store = host.Store("files");
    var volumes = store.Core.Volumes.Snapshot().Select(volume => volume.Record.Number).ToArray();
    Assert.That(volumes, Has.Length.GreaterThan(1));
    await host.StopAsync();
    foreach (var number in volumes)
      await WriteAsync(KeyIn(store.Id, BlobKeys.OfVolume(number)), missing ? null : Garbage, crashed);

    await host.StartAgainAsync();
    // Saved totals that name a volume without a record cannot be used.
    Assert.That(host.Store("files").CountedRecords, Is.EqualTo(crashed || missing));
    files = await host.Storage.GetContainerAsync("files");
    for (var index = 0; index < contents.Length; ++index)
      Assert.That(await ReadAsync(files, $"b{index}"), Is.EqualTo(contents[index]));
    await files.UploadAsync("more", contents[0]);
    for (var index = 0; index < contents.Length; index += 2)
      await files.DeleteAsync($"b{index}");
    await RunRoundsAsync(host);
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
    files = await host.Storage.GetContainerAsync("files");
    for (var index = 1; index < contents.Length; index += 2)
      Assert.That(await ReadAsync(files, $"b{index}"), Is.EqualTo(contents[index]));
    Assert.That(await ReadAsync(files, "more"), Is.EqualTo(contents[0]));
    Assert.That(host.Store("files").Core.Volumes.StoredBytes(), Is.LessThan(10 * MiB));
  }

  [Test]
  public async Task ADamagedUploadCanBeFoundAndAborted([Values] bool crashed)
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: new Log());
    var files = await host.Storage.CreateContainerAsync("files");
    var upload = await files.BeginUploadAsync("big");
    await upload.UploadPartAsync(1, Bytes(100 * KiB, 1));
    var id = host.Store("files").Id;
    await host.StopAsync();
    await WriteAsync(KeyIn(id, BlobKeys.OfUpload(Guid.ParseExact(upload.Id, "N"))), Garbage, crashed);
    await host.StartAgainAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.EqualTo(100 * KiB));
    var found = new List<BlobUploadItem>();
    await foreach (var item in files.EnumerateUploadsAsync())
      found.Add(item);
    Assert.That((found.Single().Id, found.Single().Name), Is.EqualTo((upload.Id, (string)null)));
    var resumed = await files.ResumeUploadAsync(upload.Id);
    await Assert.ThrowsAsync<BlobCorruptionException>(() => resumed.CompleteAsync());
    await resumed.AbortAsync();
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.Zero);
    await RunRoundsAsync(host);
    Assert.That(host.Store("files").Core.Orphans, Is.Empty);
    await Assert.ThrowsAsync<BlobUploadNotFoundException>(() => files.ResumeUploadAsync(upload.Id));
  }

  [Test]
  public async Task ADamagedPartOfAnUploadIsUploadedAgain([Values] bool crashed)
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: new Log());
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files");
    var upload = await files.BeginUploadAsync("big");
    var content = Bytes(200 * KiB, 1);
    await upload.UploadPartAsync(1, content.AsMemory(0, 100 * KiB));
    await upload.UploadPartAsync(2, content.AsMemory(100 * KiB));
    var id = host.Store("files").Id;
    await host.StopAsync();
    await WriteAsync(KeyIn(id, BlobKeys.OfPart(Guid.ParseExact(upload.Id, "N"), 1)), Garbage, crashed);
    await host.StartAgainAsync();
    files = await host.Storage.GetContainerAsync("files");
    upload = await files.ResumeUploadAsync(upload.Id);
    Assert.That((await upload.GetPartsAsync()).Select(part => part.Number), Is.EqualTo(new[] { 2 }));
    await Assert.ThrowsAsync<BlobCorruptionException>(() => upload.CompleteAsync());
    await upload.UploadPartAsync(1, content.AsMemory(0, 100 * KiB));
    await upload.CompleteAsync();
    Assert.That(await ReadAsync(files, "big"), Is.EqualTo(content));
    Assert.That(host.Store("files").Core.Damage.HoldsVolumes, Is.False);
  }

  [Test]
  public async Task ADamagedStagedBlobExpires([Values] bool crashed)
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(stageLifetime: TimeSpan.FromSeconds(2)), logger: new Log());
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files");
    var stage = await files.StageAsync(Bytes(100 * KiB, 1));
    var store = host.Store("files");
    byte[] key;
    using (var stages = store.Core.Records.CreateIterator())
    {
      stages.Seek(BlobKeys.EveryStage.Lower);
      Assert.That(stages.Next(), Is.True);
      key = stages.CurrentKey.ToArray();
    }
    await host.StopAsync();
    await WriteAsync(KeyIn(store.Id, key), Garbage, crashed);
    await host.StartAgainAsync();
    files = await host.Storage.GetContainerAsync("files");
    await Assert.ThrowsAsync<BlobCorruptionException>(() => files.GetPropertiesAsync(stage.Reference));
    await TestServer.WaitUntilAsync(async () =>
    {
      await host.RunRoundsAsync();
      return (await files.GetStatisticsAsync()).Blobs == 0;
    });
    Assert.That(host.Store("files").Core.Damage.HoldsVolumes, Is.False);
  }

  [Test]
  public async Task ADamagedCatalogEntryLeavesOutOnlyItsContainer()
  {
    var log = new Log();
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: log);
    var content = Bytes(100 * KiB, 1);
    await (await host.Storage.CreateContainerAsync("a")).UploadAsync("sample", content);
    await (await host.Storage.CreateContainerAsync("b")).UploadAsync("sample", content);
    var id = host.Store("b").Id;
    await host.StopAsync();
    var original = await WriteAsync(BlobMetadata.ContainerKey(id), Garbage);

    await host.StartAgainAsync();
    Assert.That(await host.Storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "a" }));
    Assert.That(log.Count($"Container {id} is unavailable"), Is.EqualTo(1));
    Assert.That(await ReadAsync(await host.Storage.GetContainerAsync("a"), "sample"), Is.EqualTo(content));
    await host.Storage.Backups.CreateAsync("partial");
    Assert.That(log.Count($"leaves out the unavailable containers {id}"), Is.EqualTo(1));
    // A new container of the name gets an ID and files of its own.
    await (await host.Storage.CreateContainerAsync("b")).UploadAsync("other", content);
    var second = host.Store("b").Id;
    Assert.That(second, Is.GreaterThan(id));
    await RunRoundsAsync(host);
    await host.StopAsync();

    // Of two containers of one name, the server serves one, and keeps the other's data.
    await WriteAsync(BlobMetadata.ContainerKey(id), original);
    await host.StartAgainAsync();
    Assert.That(await ReadAsync(await host.Storage.GetContainerAsync("b"), "sample"), Is.EqualTo(content));
    Assert.That(log.Count($"Container {second} is unavailable"), Is.EqualTo(1));
  }

  [Test]
  public async Task ADamagedSequenceContinuesAfterTheContainersThereAre()
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: new Log());
    await host.Storage.CreateContainerAsync("a");
    await host.Storage.CreateContainerAsync("b");
    var last = host.Store("b").Id;
    await host.StopAsync();
    await WriteAsync(Composite.CompositeKey.Create(0L, "sequence"), Garbage);
    await host.StartAgainAsync();
    Assert.That(await host.Storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "a", "b" }));
    await host.Storage.CreateContainerAsync("c");
    Assert.That(host.Store("c").Id, Is.EqualTo(last + 1));
    await host.RestartAsync();
    Assert.That(host.Database.Metadata.Last, Is.EqualTo(last + 1));
  }

  [Test]
  public async Task ADamagedLoginLocksOutOnlyItsUser()
  {
    var log = new Log();
    var options = new ZoneTreeBlobServerOptions { DataDirectory = root.FullName, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)], Logger = log };
    static byte[] UserKey(string name) => Composite.CompositeKey.Create(0L, "user", name);
    static ValueTask<ZoneTreeBlobClient> ConnectAsync(ZoneTreeBlobServer server, string name) => ZoneTreeBlobClient.ConnectAsync(new()
    {
      UserName = name, Password = name + "-secret-0123456789", Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
    });
    static ZoneTreeBlobUser User(string name) => ZoneTreeBlobUser.Create(name, name + "-secret-0123456789", isAdmin: true);

    await ZoneTreeBlobServer.InitializeAsync(root.FullName, User("owner"));
    using (var metadata = await BlobMetadata.OpenAsync(root.FullName, true))
      await metadata.SetUserAsync(User("second"));
    await WriteAsync(UserKey("second"), Garbage);
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    {
      Assert.That(log.Count("login 'second'"), Is.EqualTo(1));
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ConnectAsync(server, "second").AsTask());
      await using var owner = await ConnectAsync(server, "owner");
      await owner.CreateContainerAsync("files");
    }

    // Without any login that reads, the storage still opens, and an offline reset gives an administrator back.
    await WriteAsync(UserKey("owner"), Garbage);
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
      Assert.That(await server.GetUsersAsync(), Is.Empty);
    await Assert.ThrowsAsync<InvalidOperationException>(() => ZoneTreeBlobServer.InitializeAsync(root.FullName, User("owner")));
    using (var metadata = await BlobMetadata.OpenAsync(root.FullName, true))
      await BlobUsers.ResetOfflineAsync(metadata, "owner", "owner-secret-0123456789", null);
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    {
      await using var owner = await ConnectAsync(server, "owner");
      Assert.That(await owner.GetContainerNamesAsync(), Is.EqualTo(new[] { "files" }));
      Assert.That((await owner.GetUsersAsync()).Single().IsAdmin, Is.True);
    }
  }

  [Test]
  public async Task ABackupWithADamagedRecordRestores()
  {
    var source = root;
    root = root.CreateSubdirectory("source");
    try
    {
      await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: new Log());
      host.DamagesRecords = true;
      var files = await host.Storage.CreateContainerAsync("files");
      await files.UploadAsync("good", Bytes(100 * KiB, 1));
      await files.UploadAsync("bad", Bytes(100 * KiB, 2));
      var id = host.Store("files").Id;
      await host.StopAsync();
      await WriteAsync(KeyIn(id, BlobKeys.OfBlob("bad")), Garbage);
      await host.StartAgainAsync();
      await host.Storage.Backups.CreateAsync("safe");
      var target = Path.Combine(source.FullName, "restored");
      await BlobBackupLocation.InDirectory(Path.Combine(root.FullName, "backups")).RestoreAsync("safe", target);
      await using var restored = await TestServer.StartAsync(target, SmallVolumes(), logger: new Log());
      files = await restored.Storage.GetContainerAsync("files");
      Assert.That(await ReadAsync(files, "good"), Is.EqualTo(Bytes(100 * KiB, 1)));
      await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "bad"));
    }
    finally { root = source; }
  }
}
