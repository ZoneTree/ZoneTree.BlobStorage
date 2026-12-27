using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>
/// What a container deletes by itself: blobs past an age, earlier versions past a number or an age, and uploads that nobody goes on with.
/// The tests sweep as if at a later time, so none waits for a rule's time to pass.
/// </summary>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class BlobRetentionTests
{
  const int KiB = 1024;
  static readonly TimeSpan Day = TimeSpan.FromDays(1);
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("retention-");

  [TearDown]
  public void Delete() => root.Delete(true);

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

  static BlobContainerOptions Versioned(long? versions = null, TimeSpan? age = null, TimeSpan? idle = null) => new()
  {
    Versioning = true,
    Retention = new() { MaximumVersions = versions, MaximumVersionAge = age, MaximumUploadIdleTime = idle }
  };

  static BlobContainerOptions Expiring(bool versioning, params (string Prefix, TimeSpan Age)[] rules)
      => new() { Versioning = versioning, Retention = Expiration(rules) };

  static BlobContainerRetention Expiration(params (string Prefix, TimeSpan Age)[] rules)
      => new() { Expiration = [.. rules.Select(rule => new BlobExpirationRule { Prefix = rule.Prefix, MaximumAge = rule.Age })] };

  static async Task<string[]> NamesAsync(IBlobContainer container, string prefix = null)
  {
    var names = new List<string>();
    await foreach (var blob in container.EnumerateAsync(prefix))
      names.Add(blob.Name);
    return [.. names];
  }

  /// <summary>Changes when a blob was last modified, as if that was some time ago.</summary>
  static async Task AgeAsync(TestServer host, string container, string name, TimeSpan age)
  {
    var core = host.Store(container).Core;
    var key = BlobKeys.OfBlob(name);
    using (await core.Records.LockAsync(key, default))
      core.Apply(new BlobChanges().Put(key, core.Find(key) with { ModifiedTicks = (DateTime.UtcNow - age).Ticks }));
  }

  /// <summary>Sweeps a container as if some time had passed.</summary>
  static Task SweepAsync(TestServer host, string name, TimeSpan later = default)
      => host.Store(name).Retention.ApplyAsync((DateTime.UtcNow + later).Ticks, default);

  static async Task<List<BlobVersionItem>> EarlierAsync(IBlobContainer container, string prefix = null)
  {
    var versions = new List<BlobVersionItem>();
    await foreach (var version in container.EnumerateVersionsAsync(prefix))
      if (!version.IsCurrent)
        versions.Add(version);
    return versions;
  }

  /// <summary>Uploads versions of a blob, and returns their tags, newest first.</summary>
  static async Task<string[]> UploadVersionsAsync(IBlobContainer container, string name, int count, int size = 100)
  {
    var tags = new List<string>();
    for (var index = 0; index < count; ++index)
      tags.Add((await container.UploadAsync(name, Bytes(size, index))).VersionTag);
    tags.Reverse();
    return [.. tags];
  }

  static async Task<List<string>> UploadsAsync(IBlobContainer container)
  {
    var uploads = new List<string>();
    await foreach (var upload in container.EnumerateUploadsAsync())
      uploads.Add(upload.Id);
    return uploads;
  }

  [Test]
  public async Task TheRulesAreSettingsThatRestartsAndBackupsKeep()
  {
    var rules = Expiration(("temp/", 30 * Day), ("", 900 * Day)) with
    {
      MaximumVersions = 3, MaximumVersionAge = 30 * Day, MaximumUploadIdleTime = 7 * Day
    };
    var target = Path.Combine(root.FullName, "restored");
    await using (var host = await TestServer.StartAsync(Path.Combine(root.FullName, "source")))
    {
      var quota = new BlobContainerQuota { MaximumBlobs = 9 };
      await host.Storage.CreateContainerAsync("made", new() { Quota = quota, Retention = rules });
      await host.Storage.GetOrCreateContainerAsync("found", new() { Retention = new() { MaximumVersions = 0 } });
      await host.Storage.CreateContainerAsync("later");
      await host.Storage.CreateContainerAsync("empty", new() { Retention = new() { Expiration = null } });
      await host.Storage.CreateContainerAsync("expiring", Expiring(false, ("ä/", Day)));
      Assert.That((await host.Storage.GetContainerPropertiesAsync("later")).Retention, Is.Null);
      await host.Storage.SetContainerRetentionAsync("later", rules);
      await host.Storage.SetContainerRetentionAsync("later", new() { MaximumVersionAge = Day });
      await host.RestartAsync();

      Assert.That((await host.Storage.GetContainerPropertiesAsync("made")).Retention, Is.EqualTo(rules));
      Assert.That((await host.Storage.GetContainerPropertiesAsync("found")).Retention, Is.EqualTo(new BlobContainerRetention { MaximumVersions = 0 }));
      Assert.That((await host.Storage.GetContainerPropertiesAsync("expiring")).Retention, Is.EqualTo(Expiration(("ä/", Day))));
      // New rules replace the ones before them, and rules that are all unset are none.
      Assert.That((await host.Storage.GetContainerPropertiesAsync("later")).Retention, Is.EqualTo(new BlobContainerRetention { MaximumVersionAge = Day }));
      Assert.That((await host.Storage.GetContainerPropertiesAsync("empty")).Retention, Is.Null);
      // Other settings change on their own.
      await host.Storage.SetContainerVersioningAsync("made", true);
      Assert.That(await host.Storage.GetContainerPropertiesAsync("made"), Is.EqualTo(new BlobContainerProperties("made", false, true, quota, rules)));
      await host.Storage.SetContainerRetentionAsync("later", null);
      Assert.That((await host.Storage.GetContainerPropertiesAsync("later")).Retention, Is.Null);
      await host.Storage.Backups.CreateAsync("full");
    }
    await BlobBackupLocation.InDirectory(Path.Combine(root.FullName, "source", "backups")).RestoreAsync("full", target);
    await using var restored = await TestServer.StartAsync(target);
    Assert.That((await restored.Storage.GetContainerPropertiesAsync("made")).Retention, Is.EqualTo(rules));
  }

  [Test]
  public async Task RulesOutOfRangeAreRefusedByTheClientAndTheServer()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    await host.Storage.CreateContainerAsync("files");
    BlobContainerRetention[] wrong =
    [
      new() { MaximumVersions = -1 },
      new() { MaximumVersionAge = TimeSpan.Zero },
      new() { MaximumVersionAge = -Day },
      new() { MaximumUploadIdleTime = TimeSpan.Zero },
      new() { MaximumVersions = 1, MaximumUploadIdleTime = TimeSpan.FromTicks(-2) },
      Expiration(("temp/", TimeSpan.Zero)),
      Expiration(("temp/", Day), ("other/", -Day))
    ];
    foreach (var rules in wrong)
    {
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Storage.SetContainerRetentionAsync("files", rules));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Storage.CreateContainerAsync("new", new() { Retention = rules }));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Store("files").Retention.SetAsync(rules, default));
    }
    // A prefix is never left out by accident, and one that no name can have is a mistake.
    BlobContainerRetention[] unusable =
    [
      new() { Expiration = [new() { MaximumAge = Day }] },
      new() { Expiration = [null] },
      Expiration((new string('a', 1025), Day)),
      Expiration(("\ud800", Day)),
      Expiration([.. Enumerable.Range(0, 101).Select(index => ($"{index}/", Day))])
    ];
    foreach (var rules in unusable)
    {
      await Assert.ThrowsAsync<ArgumentException>(() => host.Storage.SetContainerRetentionAsync("files", rules));
      await Assert.ThrowsAsync<ArgumentException>(() => host.Storage.CreateContainerAsync("new", new() { Retention = rules }));
      await Assert.ThrowsAsync<ArgumentException>(() => host.Store("files").Retention.SetAsync(rules, default));
    }
    // A client that sends one unchecked.
    static BlobContainerRetention Receive(long versions, params (string Prefix, long Ticks)[] expiration)
    {
      var reader = new FormatReader(FormatBytes.Of((versions, expiration), static (writer, sent) =>
      {
        writer.WriteBool(true);
        writer.WriteLong(sent.versions);
        writer.WriteLong(-1);
        writer.WriteLong(-1);
        writer.WriteVarUInt((ulong)sent.expiration.Length);
        foreach (var (prefix, ticks) in sent.expiration)
        {
          writer.WriteString(prefix);
          writer.WriteLong(ticks);
        }
      }));
      return WireBlobs.ReadRetention(ref reader);
    }
    Assert.That(Receive(-1, ("a", Day.Ticks)), Is.EqualTo(Expiration(("a", Day))));
    Assert.Throws<ArgumentOutOfRangeException>(() => Receive(-2));
    Assert.Throws<ArgumentOutOfRangeException>(() => Receive(-1, ("a", 0)));
    Assert.Throws<ArgumentException>(() => Receive(-1, (null, Day.Ticks)));
    Assert.Throws<InvalidDataException>(() => Receive(-1, [.. Enumerable.Repeat(("a", Day.Ticks), 101)]));
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => host.Storage.SetContainerRetentionAsync("none", null));
    Assert.That((await host.Storage.GetContainerPropertiesAsync("files")).Retention, Is.Null);
    Assert.That(await host.Storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "files" }));
  }

  [Test]
  public async Task TheScheduledSweepAppliesTheRules()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromHours(1),
      DownloadLease = TestServer.TestLease,
      StageSweepInterval = TimeSpan.FromMilliseconds(100)
    });
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 1));
    var tags = await UploadVersionsAsync(files, "a", 4);
    await TestServer.WaitUntilAsync(async () => (await EarlierAsync(files)).Count == 1);
    Assert.That((await EarlierAsync(files))[0].VersionTag, Is.EqualTo(tags[1]));
  }

  [Test]
  public async Task EachBlobKeepsItsNewestVersions()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 2));
    var other = await host.Storage.CreateContainerAsync("other", new() { Versioning = true });
    var a = await UploadVersionsAsync(files, "a", 6, 100 * KiB);
    // A name that begins with another, and one that has no more versions than it may.
    var ab = await UploadVersionsAsync(files, "a/b", 4);
    var c = await UploadVersionsAsync(files, "c", 3);
    await UploadVersionsAsync(other, "a", 6);

    await host.RunRoundsAsync();
    Assert.That((await EarlierAsync(files)).Select(version => version.VersionTag), Is.EqualTo(new[] { a[1], a[2], ab[1], ab[2], c[1], c[2] }));
    Assert.That(await ReadAsync(await files.DownloadAsync("a")), Is.EqualTo(Bytes(100 * KiB, 5)));
    Assert.That(await ReadAsync(await files.DownloadAsync("a", new() { VersionTag = a[2] })), Is.EqualTo(Bytes(100 * KiB, 3)));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.DownloadAsync("a", new() { VersionTag = a[3] }));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Versions, statistics.VersionBytes), Is.EqualTo((3L, 6L, 200L * KiB + 400)));
    Assert.That(await EarlierAsync(other), Has.Count.EqualTo(5));

    // A lower number holds for what is there already, and takes effect with the next sweep.
    await host.Storage.SetContainerRetentionAsync("files", new() { MaximumVersions = 0 });
    Assert.That(await EarlierAsync(files), Has.Count.EqualTo(6));
    await host.RunRoundsAsync();
    Assert.That(await EarlierAsync(files), Is.Empty);
    Assert.That((await files.ListAsync()).Blobs.Select(blob => blob.Name), Is.EqualTo(new[] { "a", "a/b", "c" }));
  }

  [Test]
  public async Task ADeletedBlobKeepsAsManyVersionsToRestore()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 1));
    var tags = await UploadVersionsAsync(files, "a", 3);
    await files.DeleteAsync("a");
    await SweepAsync(host, "files");
    // The marker is the newest, and takes no version's place.
    var left = await EarlierAsync(files);
    Assert.That(left.Select(version => version.IsDeleteMarker), Is.EqualTo(new[] { true, false }));
    Assert.That(left[1].VersionTag, Is.EqualTo(tags[0]));
    await files.RestoreVersionAsync("a", tags[0]);
    Assert.That(await ReadAsync(await files.DownloadAsync("a")), Is.EqualTo(Bytes(100, 2)));

    // A blob that comes and goes keeps no pile of markers.
    for (var round = 0; round < 5; ++round)
    {
      await files.UploadAsync("a", Bytes(100, round));
      await files.DeleteAsync("a");
    }
    await SweepAsync(host, "files");
    Assert.That((await EarlierAsync(files)).Select(version => version.IsDeleteMarker), Is.EqualTo(new[] { true, false }));
    await host.Storage.SetContainerRetentionAsync("files", new() { MaximumVersions = 0 });
    await SweepAsync(host, "files");
    Assert.That(await EarlierAsync(files), Is.Empty);
  }

  [Test]
  public async Task VersionsGoAnAgeAfterTheyWereReplaced([Values] bool versioningOff)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(age: 30 * Day));
    await UploadVersionsAsync(files, "a", 3);
    await UploadVersionsAsync(files, "gone", 2);
    await files.DeleteAsync("gone");
    await files.UploadAsync("single", Bytes(100, 1));
    if (versioningOff)
      await host.Storage.SetContainerVersioningAsync("files", false);

    await SweepAsync(host, "files", 30 * Day - TimeSpan.FromHours(1));
    Assert.That(await EarlierAsync(files), Has.Count.EqualTo(5));
    await SweepAsync(host, "files", 30 * Day + TimeSpan.FromHours(1));
    Assert.That(await EarlierAsync(files), Is.Empty);
    // However old, a current version stays without a rule for it.
    await SweepAsync(host, "files", 9000 * Day);
    Assert.That((await files.ListAsync()).Blobs.Select(blob => blob.Name), Is.EqualTo(new[] { "a", "single" }));
  }

  [Test]
  public async Task AVersionGoesAsSoonAsEitherRuleLetsItGo()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 2, age: Day));
    var tags = await UploadVersionsAsync(files, "a", 5);
    await SweepAsync(host, "files");
    Assert.That((await EarlierAsync(files)).Select(version => version.VersionTag), Is.EqualTo(new[] { tags[1], tags[2] }));
    await SweepAsync(host, "files", 2 * Day);
    Assert.That(await EarlierAsync(files), Is.Empty);
  }

  [Test]
  public async Task TheLongestTimesLetNothingGo()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files",
        new()
        {
          Versioning = true,
          Retention = Expiration(("", TimeSpan.MaxValue)) with
          {
            MaximumVersions = long.MaxValue, MaximumVersionAge = TimeSpan.MaxValue, MaximumUploadIdleTime = TimeSpan.MaxValue
          }
        });
    await UploadVersionsAsync(files, "a", 3);
    var upload = await files.BeginUploadAsync("b");
    await SweepAsync(host, "files", 9000 * Day);
    Assert.That(await EarlierAsync(files), Has.Count.EqualTo(2));
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "a" }));
    Assert.That(await UploadsAsync(files), Is.EqualTo(new[] { upload.Id }));
  }

  [Test]
  public async Task ASweepGoesThroughManyNamesAndLongHistories()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 1));
    // More names than a page of the scan, and one with more versions than a batch deletes.
    var names = Enumerable.Range(0, 600).Select(index => $"n/{index:D4}").ToArray();
    for (var version = 0; version < 3; ++version)
      await files.UploadManyAsync(names.Select(name => new BlobUploadContent(name, Bytes(50, version))));
    var tags = await UploadVersionsAsync(files, "long", 600);
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.EqualTo(600 * 2 + 599));

    await SweepAsync(host, "files");
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.EqualTo(601));
    Assert.That((await EarlierAsync(files, "long")).Select(version => version.VersionTag), Is.EqualTo(new[] { tags[1] }));
    Assert.That((await EarlierAsync(files, "n/")).Select(version => version.Name), Is.EqualTo(names));
  }

  [Test]
  public async Task WhatGoesFreesTheQuotaAndTheDisk()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromHours(1),
      DownloadLease = TestServer.TestLease,
      VolumeSize = BlobStorageOptions.MinimumVolumeSize,
      CompactionThreshold = 0.05
    });
    const int Large = 9 * 1024 * KiB;
    var files = await host.Storage.CreateContainerAsync("files", new()
    {
      Versioning = true,
      Quota = new() { MaximumBytes = 3 * Large },
      Retention = new() { MaximumVersions = 0, MaximumUploadIdleTime = Day }
    });
    var first = await files.UploadAsync("a", Bytes(Large, 1));
    await files.UploadAsync("a", Bytes(Large, 2));
    var upload = await files.BeginUploadAsync("b");
    await upload.UploadPartAsync(1, Bytes(Large, 3));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("c", Bytes(KiB, 4)));

    // A download that began before the sweep reads its version to the end.
    var opened = await files.DownloadAsync("a", new() { VersionTag = first.VersionTag });
    await SweepAsync(host, "files", 2 * Day);
    Assert.That(await ReadAsync(opened), Is.EqualTo(Bytes(Large, 1)));
    await files.UploadAsync("c", Bytes(KiB, 4));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Bytes, statistics.VersionBytes, statistics.UploadBytes), Is.EqualTo(((long)Large + KiB, 0L, 0L)));
    // The rounds retire what nothing uses, and delete it a lease later.
    for (var round = 0; round < 3; ++round)
    {
      await Task.Delay(TestServer.TestLease * 1.1);
      await host.RunRoundsAsync();
    }
    Assert.That((await files.GetStatisticsAsync()).StoredBytes, Is.LessThan(2 * Large));
    Assert.That(await ReadAsync(await files.DownloadAsync("a")), Is.EqualTo(Bytes(Large, 2)));
  }

  [Test]
  public async Task UploadsThatNobodyGoesOnWithAreAborted()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(idle: Day));
    var empty = await files.BeginUploadAsync("empty");
    var idle = await files.BeginUploadAsync("idle");
    await idle.UploadPartAsync(1, Bytes(100 * KiB, 1));
    // One that ends with its connection is that connection's.
    var store = host.Store("files");
    var (ephemeral, _) = await store.Uploads.BeginAsync("ephemeral", null, true, default);

    await SweepAsync(host, "files", Day - TimeSpan.FromHours(1));
    Assert.That(await UploadsAsync(files), Has.Count.EqualTo(3));
    await SweepAsync(host, "files", Day + TimeSpan.FromHours(1));
    Assert.That(await UploadsAsync(files), Is.EqualTo(new[] { BlobKeys.UploadId(ephemeral) }));
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.Zero);
    await Assert.ThrowsAsync<BlobUploadNotFoundException>(() => idle.UploadPartAsync(2, Bytes(KiB, 2)));
    await Assert.ThrowsAsync<BlobUploadNotFoundException>(() => empty.CompleteAsync());
    await store.Uploads.AbortAsync(ephemeral, default);
  }

  [Test]
  public async Task APartKeepsItsUploadAndSeldomWritesItsRecord()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(idle: Day));
    var upload = await files.BeginUploadAsync("a", new() { ContentType = "text/plain" });
    var store = host.Store("files");
    Assert.That(BlobKeys.TryParseUpload(upload.Id, out var writeId), Is.True);
    var begun = store.Uploads.Find(writeId);

    await upload.UploadPartAsync(1, Bytes(KiB, 1));
    Assert.That(store.Uploads.Find(writeId).ActiveTicks, Is.EqualTo(begun.ActiveTicks));
    // As if the upload began long ago.
    var old = begun with { StartedTicks = begun.StartedTicks - (40 * Day).Ticks, ActiveTicks = begun.ActiveTicks - (40 * Day).Ticks };
    store.Core.Apply(new BlobChanges().Put(BlobKeys.OfUpload(writeId), old.Encode()));
    await upload.UploadPartAsync(2, Bytes(KiB, 2));
    var renewed = store.Uploads.Find(writeId);
    Assert.That(renewed.ActiveTicks, Is.GreaterThanOrEqualTo(begun.ActiveTicks));
    Assert.That((renewed.Name, renewed.StartedTicks, renewed.Options.ContentType), Is.EqualTo(("a", old.StartedTicks, "text/plain")));
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.EqualTo(2 * KiB));

    await SweepAsync(host, "files");
    // The time counts from the last part, over a restart too.
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    await SweepAsync(host, "files", Day / 2);
    upload = await files.ResumeUploadAsync(upload.Id);
    await upload.CompleteAsync();
    Assert.That(await ReadAsync(await files.DownloadAsync("a")), Is.EqualTo(Bytes(KiB, 1).Concat(Bytes(KiB, 2))));
  }

  [Test]
  public async Task BlobsGoAtTheAgeTheirPrefixHas([Values] bool versioning)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files",
        Expiring(versioning, ("temp/", 7 * Day), ("temp/long/", 30 * Day), ("logs", 30 * Day), ("ü", Day)));
    var other = await host.Storage.CreateContainerAsync("other");
    // An empty blob, one in its record, one in a volume, one in parts and one of appends.
    await files.UploadAsync("temp/empty", Array.Empty<byte>());
    await files.UploadAsync("temp/small", Bytes(100, 1));
    await files.UploadAsync("temp/large", Bytes(300 * KiB, 2));
    var parts = await files.BeginUploadAsync("temp/parts");
    await parts.UploadPartAsync(1, Bytes(KiB, 3));
    await parts.CompleteAsync();
    await files.AppendAsync("temp/appends", Bytes(KiB, 4));
    foreach (var name in new[] { "temp/long/a", "temp", "temq", "Temp/a", "a/temp/b", "logs/a", "logs.txt", "log", "über", "u" })
      await files.UploadAsync(name, Bytes(10, 5));
    await other.UploadAsync("temp/a", Bytes(10, 6));
    var pending = await files.BeginUploadAsync("temp/pending");
    var staged = await files.StageAsync(new MemoryStream(Bytes(10, 7)));

    await SweepAsync(host, "files", Day - TimeSpan.FromHours(1));
    Assert.That(await NamesAsync(files), Has.Length.EqualTo(15));
    await SweepAsync(host, "files", 7 * Day - TimeSpan.FromHours(1));
    Assert.That(await NamesAsync(files), Has.Length.EqualTo(14).And.No.Member("über"));
    // The shorter time of the two that cover temp/long/ counts.
    await SweepAsync(host, "files", 7 * Day + TimeSpan.FromHours(1));
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "Temp/a", "a/temp/b", "log", "logs.txt", "logs/a", "temp", "temq", "u" }));
    await SweepAsync(host, "files", 31 * Day);
    await SweepAsync(host, "other", 9000 * Day);
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "Temp/a", "a/temp/b", "log", "temp", "temq", "u" }));
    Assert.That(await NamesAsync(other), Is.EqualTo(new[] { "temp/a" }));
    Assert.That(await UploadsAsync(files), Is.EqualTo(new[] { pending.Id }));
    Assert.That((await files.GetPropertiesAsync(staged.Reference)).Size, Is.EqualTo(10));

    Assert.That(Interlocked.Read(ref host.Database.Work.ExpiredBlobs), Is.EqualTo(9));
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.EqualTo(versioning ? 18 : 0));
    if (!versioning)
      return;
    // What expired can be restored, with the bytes it had.
    var large = (await EarlierAsync(files, "temp/large")).Single(version => !version.IsDeleteMarker);
    await files.RestoreVersionAsync("temp/large", large.VersionTag);
    Assert.That(await ReadAsync(await files.DownloadAsync("temp/large")), Is.EqualTo(Bytes(300 * KiB, 2)));
  }

  [Test]
  public async Task AnEmptyPrefixCoversTheWholeContainer()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    // The rules for versions apply in the same sweep to what the expiration left.
    var files = await host.Storage.CreateContainerAsync("files",
        new() { Versioning = true, Retention = Expiration(("", Day)) with { MaximumVersions = 0 } });
    // More than a page of the scan, with a few that stay in between.
    var names = Enumerable.Range(0, 1000).Select(index => $"n/{index:D4}").ToArray();
    await files.UploadManyAsync(names.Select(name => new BlobUploadContent(name, Bytes(50, 1))));
    var kept = names.Where((_, index) => index % 256 is 0 or 255).ToArray();
    foreach (var name in kept)
      await AgeAsync(host, "files", name, -5 * Day);
    await SweepAsync(host, "files", 2 * Day);
    Assert.That(await NamesAsync(files), Is.EqualTo(kept));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Versions, statistics.Bytes), Is.EqualTo(((long)kept.Length, 0L, 50L * kept.Length)));
    await SweepAsync(host, "files", 9 * Day);
    Assert.That(await NamesAsync(files), Is.Empty);
  }

  [Test]
  public async Task TheAgeCountsFromTheLastChangeOfTheContents()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Expiring(true, ("temp/", 7 * Day)));
    foreach (var name in new[] { "temp/overwritten", "temp/described", "temp/copied", "moved", "temp/restored" })
      await files.UploadAsync(name, Bytes(100, 1));
    await files.AppendAsync("temp/appended", Bytes(100, 1));
    foreach (var name in await NamesAsync(files))
      await AgeAsync(host, "files", name, 40 * Day);

    await files.UploadAsync("temp/overwritten", Bytes(100, 2));
    await files.AppendAsync("temp/appended", Bytes(100, 2));
    await files.CopyAsync("temp/copied", "temp/copy");
    await files.RenameAsync("moved", "temp/moved");
    var described = await files.GetPropertiesAsync("temp/described");
    // As a change of the encryption key does.
    await host.Store("files").Versions.SetMetadataAsync("temp/described", described.VersionTag, new Dictionary<string, string> { ["a"] = "b" }, default);
    await files.DeleteAsync("temp/restored");
    var restored = (await EarlierAsync(files, "temp/restored")).Single(version => !version.IsDeleteMarker);
    await files.RestoreVersionAsync("temp/restored", restored.VersionTag);

    await SweepAsync(host, "files");
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "temp/appended", "temp/copy", "temp/overwritten" }));
  }

  [Test]
  public async Task ExpiredBlobsFreeTheQuotaAndOpenDownloadsGoOn()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    const int Large = 3 * 1024 * KiB;
    var files = await host.Storage.CreateContainerAsync("files",
        new() { Retention = Expiration(("", Day)), Quota = new() { MaximumBytes = Large, MaximumBlobs = 1 } });
    await files.UploadAsync("a", Bytes(Large, 1));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("b", Bytes(Large, 2)));
    var opened = await files.DownloadAsync("a");
    await SweepAsync(host, "files", 2 * Day);
    await files.UploadAsync("b", Bytes(Large, 2));
    Assert.That(await ReadAsync(opened), Is.EqualTo(Bytes(Large, 1)));
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "b" }));
  }

  [Test]
  public async Task ADamagedBlobStaysAndHoldsUpNoOther()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files", Expiring(false, ("", Day)));
    await files.UploadManyAsync(Enumerable.Range(0, 300).Select(index => new BlobUploadContent($"{index:D3}", Bytes(50, index))));
    var core = host.Store("files").Core;
    // One that cannot be read at all, and one whose end alone is missing, which the scan does not see.
    core.Records.Upsert(BlobKeys.OfBlob("100"), [250, 1, 2, 3]);
    Assert.That(core.Records.TryGet(BlobKeys.OfBlob("255"), out var value), Is.True);
    core.Records.Upsert(BlobKeys.OfBlob("255"), value[..^5]);
    await SweepAsync(host, "files", 2 * Day);
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(2));
    Assert.That(Interlocked.Read(ref host.Database.Work.ExpiredBlobs), Is.EqualTo(298));
    Assert.That(await files.DeleteAsync("100"), Is.True);
    Assert.That(await files.DeleteAsync("255"), Is.True);
  }

  [Test]
  public async Task WhatChangesAfterTheScanStays([Values("written", "deleted", "rules", "age")] string change)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Expiring(false, ("temp/", Day)));
    await files.UploadAsync("temp/a", Bytes(100, 1));
    await files.UploadAsync("temp/b", Bytes(100, 1));
    await AgeAsync(host, "files", "temp/a", 2 * Day);
    await AgeAsync(host, "files", "temp/b", 2 * Day);
    var core = host.Store("files").Core;
    var key = BlobKeys.OfBlob("temp/a");
    Task sweep;
    using (await core.Records.LockAsync(key, default))
    {
      // The sweep has found both blobs, and waits for the lock of the first.
      sweep = SweepAsync(host, "files");
      Assert.That(sweep.IsCompleted, Is.False);
      if (change == "written")
        core.Apply(new BlobChanges().Put(key, core.Find(key) with { ModifiedTicks = DateTime.UtcNow.Ticks }));
      else if (change == "deleted")
        core.Apply(new BlobChanges().Delete(key));
      else
        await host.Storage.SetContainerRetentionAsync("files", change == "rules" ? null : Expiration(("temp/", 3 * Day)));
    }
    await sweep;
    string[] left = change switch { "written" => ["temp/a"], "deleted" => [], _ => ["temp/a", "temp/b"] };
    Assert.That(await NamesAsync(files), Is.EqualTo(left));
    Assert.That(Interlocked.Read(ref host.Database.Work.ExpiredBlobs), Is.EqualTo(change is "written" or "deleted" ? 1 : 0));
  }

  [Test]
  public async Task ABlobWrittenDuringASweepStays()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Expiring(false, ("temp/", Day)));
    var names = Enumerable.Range(0, 20).Select(index => $"temp/{index:D2}").ToArray();
    var writing = true;
    var sweeper = Task.Run(async () =>
    {
      while (Volatile.Read(ref writing))
        await SweepAsync(host, "files");
    });
    try
    {
      for (var round = 0; round < 40; ++round)
      {
        // Each blob is old enough to go until it is written again; what is acknowledged as written stays.
        foreach (var name in names)
        {
          await files.UploadAsync(name, Bytes(100, round));
          await AgeAsync(host, "files", name, 2 * Day);
        }
        await Task.WhenAll(names.Select(name => files.UploadAsync(name, Bytes(200, round))));
        foreach (var name in names)
          Assert.That(await ReadAsync(await files.DownloadAsync(name)), Is.EqualTo(Bytes(200, round)));
      }
    }
    finally
    {
      Volatile.Write(ref writing, false);
      await sweeper;
    }
    Assert.That(Interlocked.Read(ref host.Database.Work.ExpiredBlobs), Is.Positive);
  }

  [Test]
  public async Task WithoutARuleNothingGoes()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    await UploadVersionsAsync(files, "a", 4);
    var upload = await files.BeginUploadAsync("b");
    await SweepAsync(host, "files", 9000 * Day);
    // Each rule is on its own.
    await host.Storage.SetContainerRetentionAsync("files", new() { MaximumUploadIdleTime = 9001 * Day });
    await SweepAsync(host, "files", 9000 * Day);
    Assert.That(await EarlierAsync(files), Has.Count.EqualTo(3));
    await host.Storage.SetContainerRetentionAsync("files", new() { MaximumVersions = 0 });
    await SweepAsync(host, "files", 9000 * Day);
    Assert.That(await EarlierAsync(files), Is.Empty);
    Assert.That(await UploadsAsync(files), Is.EqualTo(new[] { upload.Id }));
  }

  [Test]
  public async Task DamagedVersionsTakeNoPlaceAndDamagedUploadsStay()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 1, idle: Day));
    var tags = await UploadVersionsAsync(files, "a", 4);
    var upload = await files.BeginUploadAsync("b");
    var store = host.Store("files");
    byte[] garbage = [250, 1, 2, 3];
    foreach (var tag in new[] { tags[1], tags[3] })
      store.Core.Records.Upsert(store.Versions.Find("a", tag).Value.Key, garbage);
    Assert.That(BlobKeys.TryParseUpload(upload.Id, out var writeId), Is.True);
    store.Core.Records.Upsert(BlobKeys.OfUpload(writeId), garbage);

    // The newest that can be read stays, and so does the damaged one above it; the oldest goes, damaged or not.
    await SweepAsync(host, "files", 2 * Day);
    Assert.That((await EarlierAsync(files)).Select(version => version.VersionTag), Is.EqualTo(new[] { tags[2] }));
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.EqualTo(2));
    Assert.That(await UploadsAsync(files), Is.EqualTo(new[] { upload.Id }));
    await host.Storage.SetContainerRetentionAsync("files", new() { MaximumVersions = 0 });
    await SweepAsync(host, "files");
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.Zero);
    await (await files.ResumeUploadAsync(upload.Id)).AbortAsync();
  }

  [Test]
  public async Task SweepsAndWritesOfTheSameBlobsGoTogether()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", Versioned(versions: 1));
    var writing = true;
    var writers = Enumerable.Range(0, 4).Select(async writer =>
    {
      // Two writers a name.
      var name = $"n{writer % 2}";
      for (var index = 0; index < 150; ++index)
      {
        var written = await files.UploadAsync(name, Bytes(index % 5 == 0 ? 20 * KiB : 100, index));
        if (index % 10 == 3)
          await files.DeleteAsync(name);
        if (index % 10 == 7)
        {
          // A sweep or the other writer may have taken it.
          try { await files.RestoreVersionAsync(name, written.VersionTag); }
          catch (BlobNotFoundException) { }
        }
      }
    }).ToArray();
    var sweeper = Task.Run(async () =>
    {
      while (Volatile.Read(ref writing))
        await SweepAsync(host, "files");
    });
    await Task.WhenAll(writers);
    Volatile.Write(ref writing, false);
    await sweeper;

    await SweepAsync(host, "files");
    foreach (var blob in (await files.ListAsync()).Blobs)
      Assert.That(await ReadAsync(await files.DownloadAsync(blob.Name)), Has.Length.EqualTo(blob.Size));
    foreach (var name in new[] { "n0", "n1" })
    {
      var versions = (await EarlierAsync(files, name)).Where(version => !version.IsDeleteMarker).ToArray();
      Assert.That(versions, Has.Length.EqualTo(1));
      Assert.That(await ReadAsync(await files.DownloadAsync(name, new() { VersionTag = versions[0].VersionTag })), Has.Length.EqualTo(versions[0].Size));
    }
    // The stop checks the totals against the records.
  }
}
