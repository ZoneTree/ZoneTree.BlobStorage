namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>
/// Append blobs: the first append creates one, each append adds its bytes after the others and changes the version tag,
/// appends to one blob take turns, a download reads the blob as it opened on, and appends hold to their conditions and
/// the size they expect.
/// </summary>
public sealed class BlobAppendTests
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

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name, BlobDownloadOptions options = null)
  {
    await using var download = await container.DownloadAsync(name, options);
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    return memory.ToArray();
  }

  [Test]
  public async Task AppendsAddTheirBytesInOrder()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var logs = await host.Storage.CreateContainerAsync("logs");
    var expected = new List<byte>();
    var tags = new HashSet<string>();
    BlobProperties properties = null;
    for (var index = 0; index < 5; ++index)
    {
      var piece = Bytes(10_000 * (index + 1), index);
      properties = await logs.AppendAsync("app.log", piece, new BlobAppendOptions { ContentType = "text/plain", ExpectedSize = expected.Count });
      expected.AddRange(piece);
      Assert.That(tags.Add(properties.VersionTag), Is.True);
    }
    Assert.That(properties.IsAppendBlob, Is.True);
    Assert.That(properties.Size, Is.EqualTo(expected.Count));
    Assert.That(properties.ContentType, Is.EqualTo("text/plain"));
    Assert.That(properties.Checksum, Does.EndWith("-5"));
    Assert.That(await ReadAsync(logs, "app.log"), Is.EqualTo(expected.ToArray()));
    // A range reads across the appends' edges.
    Assert.That(await ReadAsync(logs, "app.log", new BlobDownloadOptions { Offset = 9_000, Length = 30_000 }),
        Is.EqualTo(expected.Skip(9_000).Take(30_000).ToArray()));
    var listed = (await logs.ListAsync()).Blobs.Single();
    Assert.That(listed.VersionTag, Is.EqualTo(properties.VersionTag));
    Assert.That(listed.Size, Is.EqualTo(expected.Count));
  }

  [Test]
  public async Task AppendsHoldToTheirConditionsAndExpectedSize()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var logs = await host.Storage.CreateContainerAsync("logs");
    var first = await logs.AppendAsync("audit", Bytes(100, 1));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => logs.AppendAsync("audit", Bytes(10, 2), new BlobAppendOptions { ExpectedSize = 99 }));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => logs.AppendAsync("audit", Bytes(10, 2), new BlobAppendOptions { Conditions = BlobConditions.CreateOnly }));
    var second = await logs.AppendAsync("audit", Bytes(10, 2), new BlobAppendOptions { Conditions = BlobConditions.IfVersion(first.VersionTag) });
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => logs.AppendAsync("audit", Bytes(10, 3),
        new BlobAppendOptions { Conditions = BlobConditions.IfVersion(first.VersionTag) }));
    Assert.That((await logs.GetPropertiesAsync("audit")).Size, Is.EqualTo(110));
    Assert.That(second.VersionTag, Is.Not.EqualTo(first.VersionTag));

    // A blob an upload stored takes no appends, and an upload replaces an append blob.
    await logs.UploadAsync("plain", Bytes(10, 4));
    await Assert.ThrowsAsync<InvalidOperationException>(() => logs.AppendAsync("plain", Bytes(10, 5)));
    await logs.UploadAsync("audit", Bytes(20, 6));
    Assert.That((await logs.GetPropertiesAsync("audit")).IsAppendBlob, Is.False);
    await Assert.ThrowsAsync<InvalidOperationException>(() => logs.AppendAsync("audit", Bytes(10, 7)));

    // An empty append creates an empty append blob, and adds nothing to one that exists.
    var empty = await logs.AppendAsync("empty", ReadOnlyMemory<byte>.Empty);
    Assert.That((empty.IsAppendBlob, empty.Size), Is.EqualTo((true, 0L)));
    Assert.That(await ReadAsync(logs, "empty"), Is.Empty);
    Assert.That((await logs.AppendAsync("empty", ReadOnlyMemory<byte>.Empty)).VersionTag, Is.EqualTo(empty.VersionTag));
  }

  [Test]
  public async Task AStreamAppendsInPiecesAndADownloadReadsTheBlobItOpenedOn()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var logs = await host.Storage.CreateContainerAsync("logs");
    var first = Bytes(9 * MiB + 3, 10);
    using (var stream = new MemoryStream(first))
      await logs.AppendAsync("big", stream);
    var second = Bytes(5 * MiB, 11);
    await logs.AppendAsync("big", second);

    // A download opened now reads the two appends, while a third goes on.
    await using var download = await logs.DownloadAsync("big");
    var third = Bytes(1000, 12);
    await logs.AppendAsync("big", third);
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    Assert.That(memory.ToArray(), Is.EqualTo(first.Concat(second).ToArray()));
    Assert.That(await ReadAsync(logs, "big"), Is.EqualTo(first.Concat(second).Concat(third).ToArray()));
  }

  [Test]
  public async Task AppendsToOneBlobTakeTurnsAndEachReadsWhole()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var logs = await host.Storage.CreateContainerAsync("logs");
    const int Writers = 8;
    const int Each = 10;
    const int Length = 5000;
    await Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Run(async () =>
    {
      for (var index = 0; index < Each; ++index)
      {
        // Each append is one byte repeated, so a read shows whether an append's bytes stay together.
        var piece = Enumerable.Repeat((byte)(writer * Each + index), Length).ToArray();
        await logs.AppendAsync("shared", piece);
      }
    })));
    var content = await ReadAsync(logs, "shared");
    Assert.That(content, Has.Length.EqualTo(Writers * Each * Length));
    var seen = new HashSet<byte>();
    for (var offset = 0; offset < content.Length; offset += Length)
    {
      Assert.That(content.AsSpan(offset, Length).ToArray(), Is.All.EqualTo(content[offset]));
      Assert.That(seen.Add(content[offset]), Is.True);
    }
  }

  [Test]
  public async Task AnAppendThatStoppedPartWayIsFinishedAsTheStoreOpens()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var logs = await host.Storage.CreateContainerAsync("logs");
    var first = Bytes(300_000, 20);
    await logs.AppendAsync("trail", first);

    // The first append wrote its intent and its part's record, and the store stopped before the blob's record.
    var id = host.Store("logs").Id;
    var records = host.Database.Store(id).Core.Records;
    var key = BlobKeys.OfBlob("trail");
    Assert.That(records.TryGet(key, out var blob), Is.True);
    var partKey = BlobKeys.OfPart(BlobRecord.Decode(key, blob).WriteId, 1);
    Assert.That(records.TryGet(partKey, out var part), Is.True);
    await records.UpsertValueAsync(BlobKeys.OfIntent(1), BlobChanges.EncodeIntent(new (byte[], byte[])[] { (partKey, part), (key, blob) }));
    await records.DeleteKeyAsync(key);
    await records.SyncWalAsync();

    // The store opens on its first use, and finishes the append.
    await host.RestartAsync();
    logs = await host.Storage.GetContainerAsync("logs");
    Assert.That(await ReadAsync(logs, "trail"), Is.EqualTo(first));
    Assert.That((await logs.GetStatisticsAsync()).Blobs, Is.EqualTo(1));
    var second = Bytes(1000, 21);
    await logs.AppendAsync("trail", second);
    Assert.That(await ReadAsync(logs, "trail"), Is.EqualTo(first.Concat(second).ToArray()));
  }

  [Test]
  public async Task AnAppendBlobKeepsItsVersionsAndMovesWithCompaction()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromHours(1),
      DownloadLease = TestServer.TestLease,
      VolumeSize = BlobStorageOptions.MinimumVolumeSize,
      CompactionThreshold = 0.05
    });
    var logs = await host.Storage.CreateContainerAsync("logs", new BlobContainerOptions { Versioning = true });
    var expected = new List<byte>();
    for (var index = 0; index < 6; ++index)
    {
      var piece = Bytes(MiB, 30 + index);
      await logs.AppendAsync("rolling", piece);
      expected.AddRange(piece);
      await logs.UploadAsync($"gone/{index}", Bytes(MiB, 40 + index));
    }
    var tag = (await logs.GetPropertiesAsync("rolling")).VersionTag;
    for (var index = 0; index < 6; ++index)
      await logs.DeleteAsync($"gone/{index}");
    await foreach (var version in logs.EnumerateVersionsAsync("gone/"))
      await logs.DeleteVersionAsync(version.Name, version.VersionTag);
    // An upload keeps the append blob as an earlier version.
    await logs.UploadAsync("rolling", Bytes(10, 50));
    await Task.Delay(TestServer.TestLease * 2);
    var stored = (await logs.GetStatisticsAsync()).StoredBytes;
    await host.RunRoundsAsync();
    Assert.That((await logs.GetStatisticsAsync()).StoredBytes, Is.LessThan(stored));
    Assert.That(await ReadAsync(logs, "rolling", new BlobDownloadOptions { VersionTag = tag }), Is.EqualTo(expected.ToArray()));
    Assert.That((await logs.GetPropertiesAsync("rolling", tag)).IsAppendBlob, Is.True);
  }
}
