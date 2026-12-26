namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class BlobCopyTests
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

  static BlobStorageOptions SmallVolumes() => new()
  {
    CompactionInterval = TimeSpan.FromHours(1),
    DownloadLease = TestServer.TestLease,
    VolumeSize = BlobStorageOptions.MinimumVolumeSize,
    CompactionThreshold = 0.05
  };

  [Test]
  public async Task ACopyIsMadeAsItsSourceIs()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files");
    var metadata = new Dictionary<string, string> { ["owner"] = "ada" };
    var sources = new Dictionary<string, byte[]>
    {
      ["small"] = Bytes(100, 1),
      ["medium"] = Bytes(300_000, 2),
      ["large"] = Bytes(9 * MiB + 5, 3)
    };
    foreach (var (name, content) in sources)
      await files.UploadAsync(name, content, new BlobUploadOptions { ContentType = "application/x-" + name, Metadata = metadata });
    var log = Bytes(70_000, 4);
    await files.AppendAsync("log", log.AsMemory(0, 30_000), new BlobAppendOptions { ContentType = "application/x-log", Metadata = metadata });
    await files.AppendAsync("log", log.AsMemory(30_000));
    sources["log"] = log;

    foreach (var (name, content) in sources)
    {
      var source = await files.GetPropertiesAsync(name);
      var copy = await files.CopyAsync(name, "copy/" + name);
      Assert.That(await ReadAsync(files, "copy/" + name), Is.EqualTo(content), name);
      Assert.That(copy.VersionTag, Is.Not.EqualTo(source.VersionTag), name);
      Assert.That((copy.Size, copy.Checksum, copy.IsAppendBlob), Is.EqualTo((source.Size, source.Checksum, source.IsAppendBlob)), name);
      Assert.That((copy.ContentType, copy.Metadata["owner"]), Is.EqualTo((source.ContentType, "ada")), name);
    }
    // A copy of an append blob takes appends of its own.
    var more = Bytes(1000, 5);
    await files.AppendAsync("copy/log", more);
    Assert.That(await ReadAsync(files, "copy/log"), Is.EqualTo(log.Concat(more).ToArray()));
    Assert.That(await ReadAsync(files, "log"), Is.EqualTo(log));

    // The options give a copy another content type and metadata.
    var renamed = await files.CopyAsync("small", "other", new BlobCopyOptions
    {
      ContentType = "text/plain",
      Metadata = new Dictionary<string, string> { ["owner"] = "grace" }
    });
    Assert.That((renamed.ContentType, renamed.Metadata["owner"]), Is.EqualTo(("text/plain", "grace")));
  }

  [Test]
  public async Task ACopyGoesToAnotherContainer()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var source = await host.Storage.CreateContainerAsync("source");
    var target = await host.Storage.CreateContainerAsync("target");
    var content = Bytes(12 * MiB + 1, 10);
    await source.UploadAsync("movie", content);
    var copied = await target.CopyAsync("movie", "movie", new BlobCopyOptions { SourceContainer = "source" });
    Assert.That(copied.Container, Is.EqualTo("target"));

    // The copy's bytes are its own: it reads on once the source is gone and compacted away.
    await source.DeleteAsync("movie");
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That(await ReadAsync(target, "movie"), Is.EqualTo(content));
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => target.CopyAsync("movie", "again", new BlobCopyOptions { SourceContainer = "missing" }));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => target.CopyAsync("missing", "again"));
  }

  [Test]
  public async Task ACopyHoldsToItsConditionsAndReadsTheVersionItNames()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var docs = await host.Storage.CreateContainerAsync("docs", new BlobContainerOptions { Versioning = true });
    var first = await docs.UploadAsync("draft", Bytes(5000, 20));
    var second = await docs.UploadAsync("draft", Bytes(6000, 21));
    await docs.UploadAsync("final", Bytes(10, 22));

    await Assert.ThrowsAsync<BlobConditionFailedException>(() => docs.CopyAsync("draft", "final", new BlobCopyOptions { Conditions = BlobConditions.CreateOnly }));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => docs.CopyAsync("draft", "final",
        new BlobCopyOptions { SourceConditions = BlobConditions.IfVersion(first.VersionTag) }));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => docs.CopyAsync("draft", "final",
        new BlobCopyOptions { SourceVersionTag = Guid.NewGuid().ToString("N") }));

    // A copy of an earlier version replaces the destination, which stays as an earlier version of its own.
    await docs.CopyAsync("draft", "final", new BlobCopyOptions
    {
      SourceVersionTag = first.VersionTag,
      SourceConditions = BlobConditions.IfVersion(first.VersionTag)
    });
    Assert.That(await ReadAsync(docs, "final"), Is.EqualTo(Bytes(5000, 20)));
    var versions = new List<BlobVersionItem>();
    await foreach (var version in docs.EnumerateVersionsAsync("final"))
      versions.Add(version);
    Assert.That(versions, Has.Count.EqualTo(2));
    Assert.That(await ReadAsync(docs, "final", new BlobDownloadOptions { VersionTag = versions[1].VersionTag }), Is.EqualTo(Bytes(10, 22)));
    Assert.That(await ReadAsync(docs, "draft"), Is.EqualTo(Bytes(6000, 21)));
    Assert.That((await docs.GetPropertiesAsync("draft")).VersionTag, Is.EqualTo(second.VersionTag));
  }

  [Test]
  public async Task ARenameMovesTheBlobAndKeepsItsBytes()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files");
    var contents = new Dictionary<string, byte[]>();
    for (var index = 0; index < 4; ++index)
    {
      var content = Bytes(2 * MiB + index, 30 + index);
      contents[$"new/{index}"] = content;
      var uploaded = await files.UploadAsync($"old/{index}", content);
      var renamed = await files.RenameAsync($"old/{index}", $"new/{index}");
      Assert.That((renamed.Name, renamed.VersionTag), Is.EqualTo(($"new/{index}", uploaded.VersionTag)));
      await files.UploadAsync($"gone/{index}", Bytes(2 * MiB, 40 + index));
    }
    var parts = Bytes(9 * MiB, 50);
    await files.UploadAsync("parts", parts);
    await files.RenameAsync("parts", "moved/parts");
    contents["moved/parts"] = parts;
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.GetPropertiesAsync("old/0"));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(9));

    // Compaction moves the renamed blobs' bytes, which still name the keys they were written for.
    for (var index = 0; index < 4; ++index)
      await files.DeleteAsync($"gone/{index}");
    var stored = (await files.GetStatisticsAsync()).StoredBytes;
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That((await files.GetStatisticsAsync()).StoredBytes, Is.LessThan(stored));
    foreach (var (name, content) in contents)
      Assert.That(await ReadAsync(files, name), Is.EqualTo(content), name);
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    foreach (var (name, content) in contents)
      Assert.That(await ReadAsync(files, name), Is.EqualTo(content), name);
  }

  [Test]
  public async Task ARenameHoldsToItsConditions()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions { Versioning = true });
    var earlier = await files.UploadAsync("a", Bytes(5, 59));
    var a = await files.UploadAsync("a", Bytes(10, 60));
    var b = await files.UploadAsync("b", Bytes(20, 61));
    await Assert.ThrowsAsync<ArgumentException>(() => files.RenameAsync("a", "a"));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.RenameAsync("missing", "c"));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.RenameAsync("a", "b", destinationConditions: BlobConditions.CreateOnly));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.RenameAsync("a", "b", BlobConditions.IfVersion(b.VersionTag)));

    // A rename onto a blob replaces it, which stays as an earlier version.
    await files.RenameAsync("a", "b", BlobConditions.IfVersion(a.VersionTag), BlobConditions.IfVersion(b.VersionTag));
    Assert.That(await ReadAsync(files, "b"), Is.EqualTo(Bytes(10, 60)));
    Assert.That(await ReadAsync(files, "b", new BlobDownloadOptions { VersionTag = b.VersionTag }), Is.EqualTo(Bytes(20, 61)));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.GetPropertiesAsync("a"));

    // The old name keeps its earlier version, with a delete marker after it for the blob that left, as a delete leaves.
    var left = new List<BlobVersionItem>();
    await foreach (var version in files.EnumerateVersionsAsync("a"))
      left.Add(version);
    Assert.That(left.Select(version => (version.IsCurrent, version.IsDeleteMarker)), Is.EqualTo(new[] { (false, true), (false, false) }));
    Assert.That(left[1].VersionTag, Is.EqualTo(earlier.VersionTag));
    Assert.That(await ReadAsync(files, "a", new BlobDownloadOptions { VersionTag = earlier.VersionTag }), Is.EqualTo(Bytes(5, 59)));
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.EqualTo(3));

    // Without versioning, a rename leaves nothing under the old name.
    await host.Storage.SetContainerVersioningAsync("files", false);
    await files.UploadAsync("c", Bytes(10, 62));
    await files.RenameAsync("c", "d");
    var gone = new List<BlobVersionItem>();
    await foreach (var version in files.EnumerateVersionsAsync("c"))
      gone.Add(version);
    Assert.That(gone, Is.Empty);
  }

  [Test]
  public async Task ARenameThatStoppedPartWayIsFinishedAsTheStoreOpens()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(9 * MiB, 70);
    await files.UploadAsync("before", content);

    // The rename wrote its intent and the record under the new name, and the store stopped before the old one went.
    var id = host.Store("files").Id;
    var records = host.Database.Store(id).Core.Records;
    var from = BlobKeys.OfBlob("before");
    var to = BlobKeys.OfBlob("after");
    Assert.That(records.TryGet(from, out var value), Is.True);
    var moved = BlobRecord.Decode(from, value).MovedTo(from, to).Encode();
    records.Upsert(BlobKeys.OfIntent(1), BlobChanges.EncodeIntent(new (byte[], byte[])[] { (to, moved), (from, null) }));
    records.Upsert(to, moved);
    await records.SyncWalAsync();

    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await files.ListAsync()).Blobs.Select(blob => blob.Name), Is.EqualTo(new[] { "after" }));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(1));
    Assert.That(await ReadAsync(files, "after"), Is.EqualTo(content));
    // The blob keeps its parts.
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That(await ReadAsync(files, "after"), Is.EqualTo(content));
  }

  [Test]
  public async Task ACopyWhoseSyncFailsKeepsItsParts([Values] bool appended)
  {
    await using var host = await TestServer.StartAsync(DataDirectory, new() { Synchronous = SynchronousMode.Full, DownloadLease = TestServer.TestLease });
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(600_000, 80);
    if (appended)
      await files.AppendAsync("source", content);
    else
    {
      var upload = await files.BeginUploadAsync("source");
      await upload.UploadPartAsync(1, content);
      await upload.CompleteAsync();
    }

    // The sync that would acknowledge the copy fails once the copy's record is stored.
    var records = host.Store("files").Core.Records;
    var metadata = host.Database.Metadata;
    var syncs = metadata.Syncs;
    metadata.Syncs = new FlushCoalescer(() =>
    {
      if (records.TryGet(BlobKeys.OfBlob("copy"), out _))
        throw new IOException("Injected sync failure");
      metadata.Tree.SyncWalAsync().GetAwaiter().GetResult();
    });
    await Assert.ThrowsAsync<IOException>(() => files.CopyAsync("source", "copy"));
    metadata.Syncs = syncs;
    Assert.That(host.Store("files").Core.Orphans, Is.Empty);

    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That(await ReadAsync(files, "copy"), Is.EqualTo(content));
    await host.RestartAsync();
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That(await ReadAsync(files, "copy"), Is.EqualTo(content));
  }
}
