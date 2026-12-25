using ZoneTree.Composite;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>
/// Earlier versions of blobs: with versioning on, an overwrite keeps the version it replaces and a delete keeps it with
/// a delete marker; versions read, restore and are deleted one by one, list in order, and survive restarts and
/// compaction; versioning turns on and off while the container serves.
/// </summary>
public sealed class BlobVersionTests
{
  const int MiB = 1024 * 1024;
  string DataDirectory;

  [SetUp]
  public void SetUp() => DataDirectory = Directory.CreateTempSubdirectory("blob-test-").FullName;

  [TearDown]
  public void TearDown()
  {
    if (Directory.Exists(DataDirectory))
      Directory.Delete(DataDirectory, recursive: true);
  }

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name, string versionTag = null)
  {
    await using var download = await container.DownloadAsync(name, new BlobDownloadOptions { VersionTag = versionTag });
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    return memory.ToArray();
  }

  static async Task<List<BlobVersionItem>> VersionsAsync(IBlobContainer container, string prefix = null)
  {
    var versions = new List<BlobVersionItem>();
    await foreach (var version in container.EnumerateVersionsAsync(prefix))
      versions.Add(version);
    return versions;
  }

  [Test]
  public async Task NamesAndTheirVersionsListInTheOrderOfTheirCodePoints()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    // A character above the surrogates and one past them: UTF-16 sorts the second first, code points the first.
    var high = char.ConvertFromUtf32(0xE000);
    var astral = char.ConvertFromUtf32(0x1F600);
    string[] names = ["b", "a" + astral + "/two", "a" + high, "a" + astral, "a" + high + "/one"];
    foreach (var name in names)
    {
      await docs.UploadAsync(name, Bytes(10, 1));
      await docs.UploadAsync(name, Bytes(10, 2));
    }
    var ordered = names.Order(CompositeKey.TextComparerAscending).ToArray();
    Assert.That(ordered, Is.EqualTo(new[] { "a" + high, "a" + high + "/one", "a" + astral, "a" + astral + "/two", "b" }));

    // Blobs list in that order, whole, a page at a time, and by their folders.
    Assert.That((await docs.ListAsync()).Blobs.Select(item => item.Name), Is.EqualTo(ordered));
    var paged = new List<string>();
    for (string token = null; ;)
    {
      var page = await docs.ListAsync(new BlobListOptions { PageSize = 1, ContinuationToken = token });
      paged.AddRange(page.Blobs.Select(item => item.Name));
      if ((token = page.ContinuationToken) == null)
        break;
    }
    Assert.That(paged, Is.EqualTo(ordered));
    var folders = await docs.ListAsync(new BlobListOptions { Prefix = "a", Delimiter = "/" });
    Assert.That(folders.Blobs.Select(item => item.Name), Is.EqualTo(new[] { "a" + high, "a" + astral }));
    Assert.That(folders.Prefixes, Is.EqualTo(new[] { "a" + high + "/", "a" + astral + "/" }));

    // Versions list each name's current version, then its earlier one, in the same order, whole or a version a page.
    var expected = ordered.SelectMany(name => new[] { (name, true), (name, false) }).ToArray();
    Assert.That((await VersionsAsync(docs)).Select(version => (version.Name, version.IsCurrent)), Is.EqualTo(expected));
    var store = host.Store("docs");
    var versions = new List<(string, bool)>();
    for (string token = null; ;)
    {
      var (items, next) = store.Versions.List(null, token, pageSize: 1);
      versions.AddRange(items.Select(version => (version.Name, version.IsCurrent)));
      if ((token = next) == null)
        break;
    }
    Assert.That(versions, Is.EqualTo(expected));

    // A prefix or a delimiter that is not well-formed text matches no names, and is refused.
    var lone = new string((char)0xD800, 1);
    Assert.Throws<ArgumentException>(() => store.Writes.List(lone, null, 10, null));
    Assert.Throws<ArgumentException>(() => store.Writes.List("a", lone, 10, null));
  }

  [Test]
  public async Task AnOverwriteKeepsTheVersionItReplaces()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    Assert.That((await host.Storage.GetContainerPropertiesAsync("docs")).Versioning, Is.True);
    // A blob kept in its record, one in extents, and one made of parts.
    var contents = new[] { Bytes(100, 1), Bytes(300_000, 2), Bytes(9 * MiB, 3) };
    var tags = new List<string>();
    foreach (var content in contents)
      tags.Add((await docs.UploadAsync("report", content, new BlobUploadOptions { ContentType = $"v{tags.Count}" })).VersionTag);

    var versions = await VersionsAsync(docs);
    Assert.That(versions.Select(version => version.VersionTag), Is.EqualTo(Enumerable.Reverse(tags)));
    Assert.That(versions.Select(version => version.IsCurrent), Is.EqualTo(new[] { true, false, false }));
    Assert.That(versions.Select(version => version.Size), Is.EqualTo(contents.Select(content => (long)content.Length).Reverse()));
    for (var index = 0; index < contents.Length; ++index)
    {
      Assert.That(await ReadAsync(docs, "report", tags[index]), Is.EqualTo(contents[index]), $"version {index}");
      Assert.That((await docs.GetPropertiesAsync("report", tags[index])).ContentType, Is.EqualTo($"v{index}"));
    }
    Assert.That(await ReadAsync(docs, "report"), Is.EqualTo(contents[2]));
    var statistics = await docs.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Bytes), Is.EqualTo((1L, (long)contents[2].Length)));
    Assert.That((statistics.Versions, statistics.VersionBytes), Is.EqualTo((2L, (long)(contents[0].Length + contents[1].Length))));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => docs.GetPropertiesAsync("report", Guid.NewGuid().ToString("N")));

    // A range of an earlier version reads as one of the current does.
    await using (var range = await docs.DownloadAsync("report", new BlobDownloadOptions { VersionTag = tags[1], Offset = 1000, Length = 5000 }))
    {
      using var memory = new MemoryStream();
      await range.Content.CopyToAsync(memory);
      Assert.That(memory.ToArray(), Is.EqualTo(contents[1].AsSpan(1000, 5000).ToArray()));
    }
  }

  [Test]
  public async Task ADeleteKeepsTheVersionWithADeleteMarker()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    var content = Bytes(200_000, 4);
    var tag = (await docs.UploadAsync("notes", content)).VersionTag;
    Assert.That(await docs.DeleteAsync("notes"), Is.True);
    await Assert.ThrowsAsync<BlobNotFoundException>(() => docs.GetPropertiesAsync("notes"));
    Assert.That((await docs.ListAsync()).Blobs, Is.Empty);
    Assert.That(await docs.DeleteAsync("notes"), Is.False);

    var versions = await VersionsAsync(docs);
    Assert.That(versions.Select(version => (version.IsDeleteMarker, version.IsCurrent)), Is.EqualTo(new[] { (true, false), (false, false) }));
    Assert.That(versions[1].VersionTag, Is.EqualTo(tag));
    Assert.That(await ReadAsync(docs, "notes", tag), Is.EqualTo(content));
    // A delete marker holds no bytes to read or restore.
    await Assert.ThrowsAsync<BlobNotFoundException>(() => docs.GetPropertiesAsync("notes", versions[0].VersionTag));
    await Assert.ThrowsAsync<ArgumentException>(() => docs.RestoreVersionAsync("notes", versions[0].VersionTag));

    // Restoring the version makes it current again, as it was.
    var restored = await docs.RestoreVersionAsync("notes", tag, BlobConditions.CreateOnly);
    Assert.That(restored.VersionTag, Is.EqualTo(tag));
    Assert.That(await ReadAsync(docs, "notes"), Is.EqualTo(content));
    versions = await VersionsAsync(docs);
    Assert.That(versions.Select(version => (version.IsCurrent, version.IsDeleteMarker)), Is.EqualTo(new[] { (true, false), (false, true) }));
  }

  [Test]
  public async Task ARestoreKeepsTheVersionItReplacesAndHoldsToItsConditions()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    var first = await docs.UploadAsync("plan", Bytes(10, 5));
    var second = await docs.UploadAsync("plan", Bytes(20, 6));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => docs.RestoreVersionAsync("plan", first.VersionTag, BlobConditions.IfVersion(first.VersionTag)));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => docs.RestoreVersionAsync("plan", Guid.NewGuid().ToString("N")));

    await docs.RestoreVersionAsync("plan", first.VersionTag, BlobConditions.IfVersion(second.VersionTag));
    Assert.That(await ReadAsync(docs, "plan"), Is.EqualTo(Bytes(10, 5)));
    var versions = await VersionsAsync(docs);
    Assert.That(versions.Select(version => version.VersionTag), Is.EqualTo(new[] { first.VersionTag, second.VersionTag }));
    Assert.That(await ReadAsync(docs, "plan", second.VersionTag), Is.EqualTo(Bytes(20, 6)));
  }

  [Test]
  public async Task AnEarlierVersionIsDeletedForGood()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromHours(1),
      DownloadLease = TestServer.TestLease,
      VolumeSize = BlobStorageOptions.MinimumVolumeSize,
      CompactionThreshold = 0.05
    });
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    var tags = new List<string>();
    for (var index = 0; index < 4; ++index)
      tags.Add((await docs.UploadAsync("big", Bytes(3 * MiB, 10 + index))).VersionTag);
    var current = tags[^1];
    await Assert.ThrowsAsync<ArgumentException>(() => docs.DeleteVersionAsync("big", current));
    Assert.That(await docs.DeleteVersionAsync("big", Guid.NewGuid().ToString("N")), Is.False);
    var stored = (await docs.GetStatisticsAsync()).StoredBytes;
    foreach (var tag in tags.Take(3))
      Assert.That(await docs.DeleteVersionAsync("big", tag), Is.True);
    Assert.That((await VersionsAsync(docs)).Select(version => version.VersionTag), Is.EqualTo(new[] { current }));
    var statistics = await docs.GetStatisticsAsync();
    Assert.That((statistics.Versions, statistics.VersionBytes), Is.EqualTo((0L, 0L)));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => docs.GetPropertiesAsync("big", tags[0]));

    // Compaction reclaims their space, and the current version reads on.
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That((await docs.GetStatisticsAsync()).StoredBytes, Is.LessThan(stored));
    Assert.That(await ReadAsync(docs, "big"), Is.EqualTo(Bytes(3 * MiB, 13)));
  }

  [Test]
  public async Task VersioningTurnsOnAndOffWhileTheContainerServes()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs");
    Assert.That((await host.Storage.GetContainerPropertiesAsync("docs")).Versioning, Is.False);
    await docs.UploadAsync("draft", Bytes(10, 20));
    await docs.UploadAsync("draft", Bytes(10, 21));
    Assert.That(await VersionsAsync(docs), Has.Count.EqualTo(1));

    // From here on an overwrite keeps the version it replaces, the one current as versioning turned on among them.
    var before = (await docs.GetPropertiesAsync("draft")).VersionTag;
    await host.Storage.SetContainerVersioningAsync("docs", true);
    Assert.That((await host.Storage.GetContainerPropertiesAsync("docs")).Versioning, Is.True);
    var kept = await docs.UploadAsync("draft", Bytes(10, 22));
    await docs.UploadAsync("draft", Bytes(10, 23));
    Assert.That((await VersionsAsync(docs)).Select(version => version.VersionTag).Skip(1), Is.EqualTo(new[] { kept.VersionTag, before }));

    // Turning it off keeps the earlier versions there are, and keeps no new ones.
    await host.Storage.SetContainerVersioningAsync("docs", false);
    await docs.UploadAsync("draft", Bytes(10, 24));
    var versions = await VersionsAsync(docs);
    Assert.That(versions.Select(version => version.VersionTag).Skip(1), Is.EqualTo(new[] { kept.VersionTag, before }));
    Assert.That(await ReadAsync(docs, "draft", kept.VersionTag), Is.EqualTo(Bytes(10, 22)));
    Assert.That(await ReadAsync(docs, "draft"), Is.EqualTo(Bytes(10, 24)));
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => host.Storage.SetContainerVersioningAsync("missing", true));
  }

  [Test]
  public async Task EarlierVersionsSurviveARestartAndCompaction()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromHours(1),
      DownloadLease = TestServer.TestLease,
      VolumeSize = BlobStorageOptions.MinimumVolumeSize,
      CompactionThreshold = 0.05
    });
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    var kept = new Dictionary<string, byte[]>();
    for (var index = 0; index < 6; ++index)
    {
      var content = Bytes(MiB + index, 30 + index);
      kept[(await docs.UploadAsync("kept", content)).VersionTag] = content;
      await docs.UploadAsync($"gone/{index}", Bytes(MiB, 40 + index));
    }
    for (var index = 0; index < 6; ++index)
      await docs.DeleteAsync($"gone/{index}");
    foreach (var gone in (await VersionsAsync(docs, "gone/")).Where(version => !version.IsCurrent))
      await docs.DeleteVersionAsync(gone.Name, gone.VersionTag);

    await host.RestartAsync();
    docs = await host.Storage.GetContainerAsync("docs");
    Assert.That((await host.Storage.GetContainerPropertiesAsync("docs")).Versioning, Is.True);
    var stored = (await docs.GetStatisticsAsync()).StoredBytes;
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That((await docs.GetStatisticsAsync()).StoredBytes, Is.LessThan(stored));
    foreach (var (tag, content) in kept)
      Assert.That(await ReadAsync(docs, "kept", tag), Is.EqualTo(content));
    var statistics = await docs.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Versions), Is.EqualTo((1L, 5L)));
  }

  [Test]
  public async Task VersionsListInNameOrderAcrossPages()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    // Names that a zero character and a prefix set apart.
    var names = new[] { "a", "a\0", "a\0b", "ab", "b" };
    var expected = new List<(string, string)>();
    var seed = 50;
    foreach (var name in names)
    {
      var tags = new List<string>();
      for (var version = 0; version < 3; ++version)
        tags.Add((await docs.UploadAsync(name, Bytes(10, ++seed))).VersionTag);
      tags.Reverse();
      expected.AddRange(tags.Select(tag => (name, tag)));
    }
    var all = await VersionsAsync(docs);
    Assert.That(all.Select(version => (version.Name, version.VersionTag)), Is.EqualTo(expected));
    Assert.That((await VersionsAsync(docs, "a\0")).Select(version => version.Name).Distinct(), Is.EqualTo(new[] { "a\0", "a\0b" }));

    // Pages of any size resume where the one before ended.
    var store = host.Store("docs");
    foreach (var pageSize in new[] { 1, 2, 4 })
    {
      var paged = new List<(string, string)>();
      string token = null;
      do
      {
        var (items, next) = store.Versions.List(null, token, pageSize);
        Assert.That(items, Has.Count.LessThanOrEqualTo(pageSize));
        paged.AddRange(items.Select(item => (item.Name, item.VersionTag)));
        token = next;
      }
      while (token != null);
      Assert.That(paged, Is.EqualTo(expected), $"pages of {pageSize}");
    }
    Assert.Throws<ArgumentException>(() => store.Versions.List(null, "bad token", 10));
  }

  [Test]
  public async Task ADeleteThatStoppedPartWayIsFinishedAsTheStoreOpens()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    var content = Bytes(300_000, 60);
    var tag = (await docs.UploadAsync("page", content)).VersionTag;

    // The delete wrote its intent and kept the version, and the store stopped before the blob's record went.
    var id = host.Store("docs").Id;
    var records = host.Database.Store(id).Core.Records;
    var key = BlobKeys.OfBlob("page");
    Assert.That(records.TryGet(key, out var current), Is.True);
    var record = BlobRecord.Decode(key, current);
    var now = DateTime.UtcNow.Ticks;
    var kept = BlobKeys.OfVersion("page", now, record.WriteId);
    var marker = BlobRecord.DeleteMarker(now);
    var changes = new (byte[], byte[])[]
    {
      (kept, record.MovedTo(key, kept).Encode()), (key, null), (BlobKeys.OfVersion("page", now + 1, marker.WriteId), marker.Encode())
    };
    await records.UpsertValueAsync(BlobKeys.OfIntent(1), BlobChanges.EncodeIntent(changes));
    await records.UpsertValueAsync(kept, changes[0].Item2);
    await records.SyncWalAsync();

    await host.RestartAsync();
    docs = await host.Storage.GetContainerAsync("docs");
    var statistics = await docs.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Versions), Is.EqualTo((0L, 2L)));
    Assert.That((await VersionsAsync(docs)).Select(version => (version.IsDeleteMarker, version.VersionTag == tag)),
        Is.EqualTo(new[] { (true, false), (false, true) }));
    Assert.That(await ReadAsync(docs, "page", tag), Is.EqualTo(content));
    Assert.That((host.Database.Store(id).Core.Records).TryGet(BlobKeys.OfIntent(1), out _), Is.False);
  }
}
