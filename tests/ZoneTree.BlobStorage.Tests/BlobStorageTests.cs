using System.Security.Cryptography;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Composite;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class BlobStorageTests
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

  static async Task<byte[]> ReadAllAsync(BlobDownload download)
  {
    await using (download)
    {
      using var memory = new MemoryStream();
      await download.Content.CopyToAsync(memory);
      return memory.ToArray();
    }
  }

  static async Task<byte[]> DownloadAsync(IBlobContainer container, string name, BlobDownloadOptions options = null)
      => await ReadAllAsync(await container.DownloadAsync(name, options));

  [Test]
  public async Task StageExpirationSurvivesRestartAndRunsIndependentlyOfCompaction()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, new()
    {
      StageLifetime = TimeSpan.FromSeconds(1),
      StageSweepInterval = TimeSpan.FromMilliseconds(100),
      CompactionInterval = TimeSpan.FromHours(1)
    });
    var container = await host.Storage.CreateContainerAsync("files");
    var stage = await container.StageAsync(Bytes(1024, 17));
    Assert.That((await container.GetPropertiesAsync(stage.Reference)).Size, Is.EqualTo(1024));
    await host.RestartAsync();
    container = await host.Storage.GetContainerAsync("files");
    await TestServer.WaitUntilAsync(async () =>
    {
      try { await container.GetPropertiesAsync(stage.Reference); }
      catch (BlobNotFoundException) { return true; }
      return false;
    });
    Assert.That(DateTimeOffset.UtcNow, Is.GreaterThanOrEqualTo(stage.ExpiresAt));
  }

  [Test]
  public async Task CatalogDamageKeepsTheVolumesOfItsContainer()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("data");
    var original = Bytes(10000, 13);
    await container.UploadAsync("sample", original);
    await host.StopAsync();
    var path = Path.Combine(DataDirectory, BlobMetadata.DirectoryName);
    var key = BlobMetadata.ContainerKey(1);
    async Task ToggleDamageAsync()
    {
      using var tree = BlobMetadata.Factory(path).Open();
      Assert.That(tree.TryGet(key, out var bytes), Is.True);
      bytes = bytes.ToArray();
      bytes[^1] ^= 1;
      tree.Upsert(key, bytes);
      await tree.SyncWalAsync();
    }
    await ToggleDamageAsync();
    await host.StartAgainAsync();
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => host.Storage.GetContainerAsync("data"));
    await host.RunRoundsAsync();
    await host.StopAsync();
    await ToggleDamageAsync();
    await host.StartAgainAsync();
    container = await host.Storage.GetContainerAsync("data");
    Assert.That(await ReadAllAsync(await container.DownloadAsync("sample")), Is.EqualTo(original));
  }

  [Test]
  public async Task WritesThatRunAtOnceIntoANewVolumeAllLand()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("concurrent");
    var contents = Enumerable.Range(0, 40).Select(index => Bytes(10 * 1024, index)).ToArray();
    await Task.WhenAll(contents.Select((content, index) => container.UploadAsync($"blob-{index}", content)));
    for (var index = 0; index < contents.Length; ++index)
      Assert.That(await DownloadAsync(container, $"blob-{index}"), Is.EqualTo(contents[index]), $"blob-{index}");
  }

  [Test]
  public async Task ContainersAreCreatedFoundListedAndDeleted()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var storage = host.Storage;
    var photos = await storage.CreateContainerAsync("photos");
    Assert.That(photos.Name, Is.EqualTo("photos"));
    await Assert.ThrowsAsync<BlobContainerAlreadyExistsException>(() => storage.CreateContainerAsync("photos"));
    Assert.That((await storage.GetOrCreateContainerAsync("photos")).Name, Is.EqualTo("photos"));
    await storage.GetOrCreateContainerAsync("logs");
    Assert.That((await storage.GetContainerAsync("logs")).Name, Is.EqualTo("logs"));
    Assert.That(await storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "logs", "photos" }));
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => storage.GetContainerAsync("videos"));
    await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateContainerAsync(""));
    await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateContainerAsync("tab\there"));
    await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateContainerAsync("lone\ud800surrogate"));

    await photos.UploadAsync("a", Bytes(100, 1));
    Assert.That(await storage.DeleteContainerAsync("photos"), Is.True);
    Assert.That(await storage.DeleteContainerAsync("photos"), Is.False);
    Assert.That(await storage.GetContainerNamesAsync(), Is.EqualTo(new[] { "logs" }));
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => photos.GetPropertiesAsync("a"));
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => photos.UploadAsync("b", Bytes(10, 2)));

    // A container of the same name is a new one.
    var again = await storage.CreateContainerAsync("photos");
    await Assert.ThrowsAsync<BlobNotFoundException>(() => again.GetPropertiesAsync("a"));
  }

  [Test]
  public async Task BlobsOfEverySizeKeepTheirBytesAndProperties()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("files");
    var metadata = new Dictionary<string, string> { ["owner"] = "ada", ["kind"] = "test" };
    var cases = new (string Name, byte[] Content)[]
    {
      ("empty", []),
      ("small", Bytes(100, 1)),
      ("medium", Bytes(200_000, 2)),
      ("one-request", Bytes(4 * MiB, 3)),
      ("pieces", Bytes(9 * MiB + 17, 4))
    };
    foreach (var (name, content) in cases)
    {
      var before = DateTimeOffset.UtcNow;
      var properties = await container.UploadAsync(name, content, new BlobUploadOptions { ContentType = "application/test", Metadata = metadata });
      Assert.That(properties.Name, Is.EqualTo(name));
      Assert.That(properties.Container, Is.EqualTo("files"));
      Assert.That(properties.Size, Is.EqualTo(content.Length));
      Assert.That(properties.ContentType, Is.EqualTo("application/test"));
      Assert.That(properties.Metadata, Is.EquivalentTo(metadata));
      // A blob larger than a request goes in parts, and its checksum is of its parts' checksums.
      Assert.That(properties.Checksum, content.Length > WireBlobs.MaximumPieceBytes ? Does.Match("^[0-9a-f]{16}-[0-9]+$") : Does.Match("^[0-9a-f]{16}$"));
      Assert.That(properties.LastModified, Is.GreaterThanOrEqualTo(before.AddSeconds(-1)));
      Assert.That(properties.CreatedAt, Is.EqualTo(properties.LastModified));
      Assert.That(await container.GetPropertiesAsync(name), Is.EqualTo(properties).Using<BlobProperties>(SameVersion));

      var download = await container.DownloadAsync(name);
      Assert.That(download.Properties.VersionTag, Is.EqualTo(properties.VersionTag));
      Assert.That(download.Length, Is.EqualTo(content.Length));
      Assert.That(await ReadAllAsync(download), Is.EqualTo(content), name);
    }

    // A stream of unknown length goes in pieces, read as they are sent; one that ends early in one request.
    var streamed = Bytes(10 * MiB + 12345, 5);
    await container.UploadAsync("streamed", new TrickleStream(streamed, 100_000));
    Assert.That(await DownloadAsync(container, "streamed"), Is.EqualTo(streamed));
    var short_ = Bytes(70_000, 6);
    await container.UploadAsync("short", new TrickleStream(short_, 7_000));
    Assert.That(await DownloadAsync(container, "short"), Is.EqualTo(short_));

    await Assert.ThrowsAsync<BlobNotFoundException>(() => container.GetPropertiesAsync("missing"));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => container.DownloadAsync("missing"));
    await Assert.ThrowsAsync<ArgumentException>(() => container.UploadAsync("", Bytes(1, 1)));
    await Assert.ThrowsAsync<ArgumentException>(() => container.UploadAsync("lone\udc00surrogate", Bytes(1, 1)));
    await Assert.ThrowsAsync<ArgumentException>(() => container.UploadAsync("x", Bytes(1, 1),
        new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["bad"] = "lone\ud800surrogate" } }));
    await Assert.ThrowsAsync<ArgumentException>(() => container.UploadAsync("x", Bytes(1, 1),
        new BlobUploadOptions { ContentType = new string('t', BlobNames.MaximumContentTypeLength + 1) }));
  }

  [Test]
  public async Task NamesContentTypesAndMetadataKeepTheirControlCharacters()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var storage = host.Storage;
    await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateContainerAsync("   "));
    var container = await storage.CreateContainerAsync("controls");
    var names = new[] { "a\0b", "a\tb", "a\u001Fb\u001Fc", "line\nbreak", "\u007F" };
    var contentType = "text/plain; note=\"line\r\nbreak\"" + new string('p', BlobNames.MaximumContentTypeLength - 32);
    var metadata = new Dictionary<string, string> { ["tab\tkey"] = "line\nvalue", ["nul"] = "\0" };
    foreach (var name in names)
    {
      var content = Bytes(name == "\u007F" ? 200_000 : 50, name.Length);
      var stored = await container.UploadAsync(name, content, new BlobUploadOptions { ContentType = contentType, Metadata = metadata });
      Assert.That(stored.Name, Is.EqualTo(name));
      var properties = await container.GetPropertiesAsync(name);
      Assert.That(properties.ContentType, Is.EqualTo(contentType));
      Assert.That(properties.Metadata, Is.EquivalentTo(metadata));
      Assert.That(await DownloadAsync(container, name), Is.EqualTo(content));
    }
    Assert.That((await container.ListAsync()).Blobs.Select(item => item.Name), Is.EqualTo(names.Order(CompositeKey.TextComparerAscending)));
    var grouped = await container.ListAsync(new BlobListOptions { Prefix = "a", Delimiter = "\u001F" });
    Assert.That(grouped.Prefixes, Is.EqualTo(new[] { "a\u001F" }));
    Assert.That(grouped.Blobs.Select(item => item.Name), Is.EqualTo(new[] { "a\0b", "a\tb" }));
    Assert.That(await container.DeleteAsync("a\0b"), Is.True);
    await Assert.ThrowsAsync<BlobNotFoundException>(() => container.GetPropertiesAsync("a\0b"));
  }

  static bool SameVersion(BlobProperties left, BlobProperties right)
      => left.Name == right.Name && left.Size == right.Size && left.VersionTag == right.VersionTag &&
          left.Checksum == right.Checksum && left.ContentType == right.ContentType &&
          left.CreatedAt == right.CreatedAt && left.LastModified == right.LastModified &&
          left.Metadata.OrderBy(entry => entry.Key).SequenceEqual(right.Metadata.OrderBy(entry => entry.Key));

  [Test]
  public async Task RangesReadAnyBytesOfABlob()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("ranges");
    var content = Bytes(9 * MiB + 1000, 7);
    await container.UploadAsync("big", content);
    var small = Bytes(2000, 8);
    await container.UploadAsync("small", small);

    // Inside a block, across blocks, across the extents of pieces, to the end, and past it.
    var ranges = new (long Offset, long? Length)[]
    {
      (0, 10), (65_530, 20), (100_000, 300_000), (4 * MiB - 5, 10), (8 * MiB - 1, 2), (9 * MiB, null), (content.Length - 1, 100), (content.Length, null)
    };
    foreach (var (offset, length) in ranges)
    {
      var download = await container.DownloadAsync("big", new BlobDownloadOptions { Offset = offset, Length = length });
      var expected = content.AsSpan((int)offset, (int)Math.Min(length ?? long.MaxValue, content.Length - offset)).ToArray();
      Assert.That(download.Offset, Is.EqualTo(offset));
      Assert.That(download.Length, Is.EqualTo(expected.Length));
      Assert.That(await ReadAllAsync(download), Is.EqualTo(expected), $"{offset}+{length}");
    }
    Assert.That(await DownloadAsync(container, "small", new BlobDownloadOptions { Offset = 1000, Length = 5 }),
        Is.EqualTo(small.AsSpan(1000, 5).ToArray()));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => container.DownloadAsync("big", new BlobDownloadOptions { Offset = content.Length + 1 }));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => container.DownloadAsync("big", new BlobDownloadOptions { Offset = -1 }));
  }

  [Test]
  public async Task AnOverwriteReplacesTheBlobAtOnceAndADownloadKeepsItsVersion()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("versions");
    var first = Bytes(3 * MiB, 9);
    var created = await container.UploadAsync("doc", first);
    var reading = await container.DownloadAsync("doc");
    var start = new byte[1000];
    await reading.Content.ReadExactlyAsync(start);

    var second = Bytes(5 * MiB + 3, 10);
    var replaced = await container.UploadAsync("doc", second);
    Assert.That(replaced.VersionTag, Is.Not.EqualTo(created.VersionTag));
    Assert.That(replaced.CreatedAt, Is.EqualTo(created.CreatedAt));
    Assert.That(replaced.LastModified, Is.GreaterThanOrEqualTo(created.LastModified));
    Assert.That(await DownloadAsync(container, "doc"), Is.EqualTo(second));

    // The download that opened on the first version reads it to its end.
    using var rest = new MemoryStream();
    await reading.Content.CopyToAsync(rest);
    await reading.DisposeAsync();
    Assert.That(start.Concat(rest.ToArray()).ToArray(), Is.EqualTo(first));

    // An upload that fails leaves the blob as it was.
    await Assert.ThrowsAsync<IOException>(() => container.UploadAsync("doc", new TrickleStream(Bytes(12 * MiB, 11), 1 * MiB, failAt: 9 * MiB)));
    Assert.That((await container.GetPropertiesAsync("doc")).VersionTag, Is.EqualTo(replaced.VersionTag));
    Assert.That(await DownloadAsync(container, "doc"), Is.EqualTo(second));
  }

  [Test]
  public async Task ConditionsHoldAgainstTheBlobAsItIs()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("conditions");
    var created = await container.UploadAsync("key", Bytes(10, 1), new BlobUploadOptions { Conditions = BlobConditions.CreateOnly });
    await Assert.ThrowsAsync<BlobConditionFailedException>(() =>
        container.UploadAsync("key", Bytes(10, 2), new BlobUploadOptions { Conditions = BlobConditions.CreateOnly }));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() =>
        container.UploadAsync("key", Bytes(5 * MiB, 2), new BlobUploadOptions { Conditions = BlobConditions.CreateOnly }));

    var updated = await container.UploadAsync("key", Bytes(20, 3), new BlobUploadOptions { Conditions = BlobConditions.IfVersion(created.VersionTag) });
    await Assert.ThrowsAsync<BlobConditionFailedException>(() =>
        container.UploadAsync("key", Bytes(20, 4), new BlobUploadOptions { Conditions = BlobConditions.IfVersion(created.VersionTag) }));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() =>
        container.UploadAsync("other", Bytes(20, 4), new BlobUploadOptions { Conditions = new BlobConditions(IfMatch: BlobConditions.AnyVersion) }));
    await container.UploadAsync("key", Bytes(20, 5), new BlobUploadOptions { Conditions = new BlobConditions(IfNoneMatch: created.VersionTag) });

    var current = await container.GetPropertiesAsync("key");
    await Assert.ThrowsAsync<BlobConditionFailedException>(() =>
        container.DownloadAsync("key", new BlobDownloadOptions { Conditions = BlobConditions.IfVersion(updated.VersionTag) }));
    Assert.That(await DownloadAsync(container, "key", new BlobDownloadOptions { Conditions = BlobConditions.IfVersion(current.VersionTag) }),
        Is.EqualTo(Bytes(20, 5)));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => container.DeleteAsync("key", BlobConditions.IfVersion(updated.VersionTag)));
    Assert.That(await container.DeleteAsync("key", BlobConditions.IfVersion(current.VersionTag)), Is.True);
    Assert.That(await container.DeleteAsync("key"), Is.False);
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => container.DeleteAsync("key", new BlobConditions(IfMatch: BlobConditions.AnyVersion)));

    // Writers racing to create a blob: one wins.
    var racers = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
    {
      try
      {
        await container.UploadAsync("race", Bytes(index % 2 == 0 ? 100 : 300_000, index), new BlobUploadOptions { Conditions = BlobConditions.CreateOnly });
        return true;
      }
      catch (BlobConditionFailedException)
      {
        return false;
      }
    })).ToArray();
    Assert.That((await Task.WhenAll(racers)).Count(won => won), Is.EqualTo(1));
  }

  [Test]
  public async Task ListingsPageThroughNamesPrefixesAndDelimiters()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("tree");
    var names = new[] { "a/1", "a/2", "a/b/3", "b", "c/x/1", "c/y/2", "c/z", "d" };
    foreach (var name in names.Reverse())
      await container.UploadAsync(name, Bytes(10, name.Length));

    var all = await container.ListAsync();
    Assert.That(all.Blobs.Select(item => item.Name), Is.EqualTo(names));
    Assert.That(all.Prefixes, Is.Empty);
    Assert.That(all.ContinuationToken, Is.Null);
    Assert.That(all.Blobs[0].Size, Is.EqualTo(10));

    var top = await container.ListAsync(new BlobListOptions { Delimiter = "/" });
    Assert.That(top.Blobs.Select(item => item.Name), Is.EqualTo(new[] { "b", "d" }));
    Assert.That(top.Prefixes, Is.EqualTo(new[] { "a/", "c/" }));

    var underC = await container.ListAsync(new BlobListOptions { Prefix = "c/", Delimiter = "/" });
    Assert.That(underC.Blobs.Select(item => item.Name), Is.EqualTo(new[] { "c/z" }));
    Assert.That(underC.Prefixes, Is.EqualTo(new[] { "c/x/", "c/y/" }));

    // Pages of two, prefixes and blobs counted together, resume after the last entry.
    var entries = new List<string>();
    string token = null;
    do
    {
      var page = await container.ListAsync(new BlobListOptions { Delimiter = "/", PageSize = 1, ContinuationToken = token });
      Assert.That(page.Blobs.Count + page.Prefixes.Count, Is.EqualTo(1));
      entries.AddRange(page.Prefixes.Concat(page.Blobs.Select(item => item.Name)));
      token = page.ContinuationToken;
    }
    while (token != null);
    Assert.That(entries, Is.EqualTo(new[] { "a/", "b", "c/", "d" }));

    var paged = new List<string>();
    token = null;
    do
    {
      var page = await container.ListAsync(new BlobListOptions { PageSize = 3, ContinuationToken = token });
      paged.AddRange(page.Blobs.Select(item => item.Name));
      token = page.ContinuationToken;
    }
    while (token != null);
    Assert.That(paged, Is.EqualTo(names));

    var enumerated = new List<string>();
    await foreach (var item in container.EnumerateAsync("c/"))
      enumerated.Add(item.Name);
    Assert.That(enumerated, Is.EqualTo(new[] { "c/x/1", "c/y/2", "c/z" }));
    await Assert.ThrowsAsync<ArgumentException>(() => container.ListAsync(new BlobListOptions { ContinuationToken = "not a token!" }));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => container.ListAsync(new BlobListOptions { PageSize = 0 }));

    // A write is in every listing that follows it.
    await container.DeleteAsync("b");
    await container.UploadAsync("a/0", Bytes(1, 1));
    Assert.That((await container.ListAsync(new BlobListOptions { Delimiter = "/" })).Blobs.Select(item => item.Name), Is.EqualTo(new[] { "d" }));
    Assert.That((await container.ListAsync(new BlobListOptions { Prefix = "a/" })).Blobs[0].Name, Is.EqualTo("a/0"));
  }

  [Test]
  public async Task BlobsSurviveARestartAndTheServerWritesANewVolume()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("durable");
    var contents = new Dictionary<string, byte[]>
    {
      ["inline"] = Bytes(500, 1), ["volume"] = Bytes(1 * MiB, 2), ["parts"] = Bytes(9 * MiB, 3), ["gone"] = Bytes(2 * MiB, 4)
    };
    foreach (var (name, content) in contents)
      await container.UploadAsync(name, content);
    await container.DeleteAsync("gone");
    contents.Remove("gone");
    var before = await container.GetStatisticsAsync();

    await host.RestartAsync();
    container = await host.Storage.GetContainerAsync("durable");
    foreach (var (name, content) in contents)
      Assert.That(await DownloadAsync(container, name), Is.EqualTo(content), name);
    var after = await container.GetStatisticsAsync();
    Assert.That(after.Blobs, Is.EqualTo(before.Blobs));
    Assert.That(after.Bytes, Is.EqualTo(before.Bytes));

    var more = Bytes(3 * MiB, 5);
    await container.UploadAsync("more", more);
    var directory = host.ContainerDirectory("durable");
    Assert.That(Directory.GetFiles(directory, "*.volume"), Has.Length.EqualTo(2));
    await host.Database.RunRoundAsync(default);
    Assert.That(host.Store("durable").Core.Volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Sealed));
    await host.RestartAsync();
    container = await host.Storage.GetContainerAsync("durable");
    Assert.That(await DownloadAsync(container, "more"), Is.EqualTo(more));
    foreach (var (name, content) in contents)
      Assert.That(await DownloadAsync(container, name), Is.EqualTo(content), name);
  }

  [Test]
  public async Task SynchronousAndAsyncReadsShareOneOrderedDownloadAcrossParts()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("mixed");
    const int partSize = 16384;
    var content = Bytes(9 * partSize, 27);
    var upload = await container.BeginUploadAsync("parts");
    for (var i = 0; i < content.Length / partSize; ++i)
      await upload.UploadPartAsync(i + 1, content.AsMemory(i * partSize, partSize));
    await upload.CompleteAsync();

    await using (var download = await container.DownloadAsync("parts"))
    {
      var stream = download.Content;
      var result = new byte[content.Length];
      Assert.That(stream.Read(result, 0, partSize), Is.EqualTo(partSize));
      var cancelled = new CancellationToken(canceled: true);
      await Assert.CatchAsync<OperationCanceledException>(() => stream.ReadAsync(result, partSize, partSize, cancelled));
      Assert.That(stream.Position, Is.EqualTo(partSize));
      await stream.ReadExactlyAsync(result.AsMemory(partSize, partSize + 1));
      stream.ReadExactly(result.AsSpan(2 * partSize + 1, 4 * partSize));
      await stream.ReadExactlyAsync(result.AsMemory(6 * partSize + 1));
      Assert.That(stream.ReadByte(), Is.EqualTo(-1));
      Assert.That(result, Is.EqualTo(content));
    }

    // Leave the read-ahead buffer full. Closing the client must still drain the producer.
    await using (var partial = await container.DownloadAsync("parts"))
      Assert.That(partial.Content.ReadByte(), Is.EqualTo(content[0]));
    await host.Storage.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
  }

  [Test]
  public async Task SynchronousReadRespectsAnInlineRange()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("small");
    await container.UploadAsync("item", "abcde"u8.ToArray());
    await using var download = await container.DownloadAsync("item", new BlobDownloadOptions { Offset = 1, Length = 3 });
    var result = new byte[5];
    Assert.That(download.Content.Read(result, 1, 4), Is.EqualTo(3));
    Assert.That(download.Content.ReadByte(), Is.EqualTo(-1));
    Assert.That(result, Is.EqualTo(new byte[] { 0, 98, 99, 100, 0 }));
  }

  [Test]
  public async Task StoredBytesThatChangeFailTheirChecksums()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("integrity");
    var content = Bytes(300_000, 12);
    await container.UploadAsync("target", content);
    var directory = host.ContainerDirectory("integrity");
    await host.StopAsync();

    // One byte of the blob's second block flips on the disk.
    var volume = Directory.GetFiles(directory, "*.volume").Single();
    var bytes = await File.ReadAllBytesAsync(volume);
    var payload = BlobVolume.HeaderSize + BlobExtentFormat.HeaderLength(BlobKeys.OfBlob("target").Length, content.Length);
    bytes[payload + 70_000] ^= 0xFF;
    await File.WriteAllBytesAsync(volume, bytes);
    await host.StartAgainAsync();

    container = await host.Storage.GetContainerAsync("integrity");
    var download = await container.DownloadAsync("target");
    var firstError = Assert.Throws<BlobCorruptionException>(() => download.Content.ReadByte());
    var error = await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAllAsync(download));
    Assert.That(error.Message, Is.EqualTo(firstError.Message));
    Assert.That(error.Message, Does.Contain("block 1"));
    // The blocks that hold no changed byte read as they were.
    Assert.That(await DownloadAsync(container, "target", new BlobDownloadOptions { Offset = 10, Length = 60_000 }),
        Is.EqualTo(content.AsSpan(10, 60_000).ToArray()));
    Assert.That(await DownloadAsync(container, "target", new BlobDownloadOptions { Offset = 140_000 }),
        Is.EqualTo(content.AsSpan(140_000).ToArray()));

    // A part, or a blob in one request, whose bytes fail the checksum the client gave stores nothing.
    var store = host.Store("integrity");
    var upload = await container.BeginUploadAsync("checked");
    using (var part = new BlobPartWriter(host.Database, store.Id, upload.Id, BlobKeys.OfBlob("checked"), 1))
    {
      await part.AppendAsync(0, Bytes(1000, 13), default);
      await Assert.ThrowsAsync<BlobCorruptionException>(() => part.CommitAsync(1000, "0000000000000000", default));
    }
    Assert.That(await upload.GetPartsAsync(), Is.Empty);
    await upload.AbortAsync();
    await Assert.ThrowsAsync<BlobNotFoundException>(() => container.GetPropertiesAsync("checked"));
    await Assert.ThrowsAsync<BlobCorruptionException>(() => store.Writes.PutAsync("checked", null, "0000000000000000", Bytes(10, 14), default));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => container.GetPropertiesAsync("checked"));
  }

  [Test]
  public async Task ManualCompactionSeparatesVolumesFromMetadataAndSkipsCleanVolumes()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(MiB, 42);
    await files.UploadAsync("dead", Bytes(8192, 1));
    await files.UploadAsync("live", content);
    await files.DeleteAsync("dead");
    await host.RestartAsync();

    // Restart seals the volume. Its hole is well below the automatic threshold.
    var volumes = host.Store("files").Core.Volumes;
    await host.RunRoundsAsync();
    Assert.That(volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Sealed));
    var maintenance = host.Storage.Maintenance;
    await maintenance.CompactMetadataAsync();
    Assert.That(volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Sealed));
    Assert.That((await maintenance.GetStatusAsync()).InMemoryRecordCount, Is.Zero);

    await maintenance.CompactVolumesAsync();
    Assert.That(volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Retired));
    Assert.That((await maintenance.GetStatusAsync()).InMemoryRecordCount, Is.Positive);
    Assert.That(volumes.Find(2).State, Is.EqualTo(BlobVolumeState.Open));
    await host.Server.Maintenance.CompactAsync();
    Assert.That(volumes.Find(2).State, Is.EqualTo(BlobVolumeState.Open));
    Assert.That((await maintenance.GetStatusAsync()).InMemoryRecordCount, Is.Zero);

    await host.RestartAsync();
    await host.Server.Maintenance.CompactVolumesAsync();
    Assert.That(host.Database.Volumes.BytesWritten, Is.Zero);
    Assert.That(await DownloadAsync(await host.Storage.GetContainerAsync("files"), "live"), Is.EqualTo(content));
  }

  [Test]
  public async Task FullCompactionReclaimsOpenVolumesAcrossContainersAndProtectsReaders()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files");
    var empty = await host.Storage.CreateContainerAsync("empty");
    var content = Bytes(MiB, 7);
    await files.UploadAsync("live", content);
    await files.UploadAsync("discard", Bytes(16384, 2));
    await files.DeleteAsync("discard");
    await empty.UploadAsync("discard", content);
    await empty.DeleteAsync("discard");
    var before = await files.GetStatisticsAsync();
    var volumes = host.Store("files").Core.Volumes;
    Assert.That(volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Open));
    await host.WaitForRecoveryCopiesAsync("files");
    var reading = await files.DownloadAsync("live");
    await host.Storage.Maintenance.CompactAsync();
    Assert.That((await host.Storage.Maintenance.GetStatusAsync()).InMemoryRecordCount, Is.Zero);
    Assert.That(volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Retired));
    Assert.That((await files.GetStatisticsAsync()).StoredBytes, Is.LessThan(before.StoredBytes));
    Assert.That((await empty.GetStatisticsAsync()).StoredBytes, Is.Zero);
    await TestServer.WaitUntilAsync(async () =>
    {
      await host.Server.Maintenance.CompactVolumesAsync();
      return Directory.GetFiles(host.ContainerDirectory("empty"), "*.volume").Length == 0;
    });
    Assert.That(Directory.GetFiles(host.ContainerDirectory("files"), "*.volume"), Has.Length.EqualTo(2));
    Assert.That(await ReadAllAsync(reading), Is.EqualTo(content));
    await TestServer.WaitUntilAsync(async () =>
    {
      await host.Storage.Maintenance.CompactVolumesAsync();
      return Directory.GetFiles(host.ContainerDirectory("files"), "*.volume").Length == 1;
    });
    await host.RestartAsync();
    Assert.That(await DownloadAsync(await host.Storage.GetContainerAsync("files"), "live"), Is.EqualTo(content));
  }

  [Test]
  public async Task ManualCompactionReportsFailedRelocationAndCanRetry()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(MiB, 42);
    await files.UploadAsync("live", content);
    await files.UploadAsync("discard", content);
    await files.DeleteAsync("discard");
    await FailingTree.RunAsync(host.Store("files"),
        async () => await Assert.ThrowsAsync<IOException>(() => host.Storage.Maintenance.CompactAsync()),
        before: key =>
        {
          if (BlobKeys.KindOf(key) == BlobKeys.Blob)
            throw new IOException("Injected relocation failure");
        });
    Assert.That(await DownloadAsync(files, "live"), Is.EqualTo(content));
    await host.Storage.Maintenance.CompactAsync();
    Assert.That(host.Store("files").Core.Volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Retired));
    Assert.That(await DownloadAsync(files, "live"), Is.EqualTo(content));
  }

  [Test]
  public async Task CompactionReclaimsTheSpaceOfDeletedAndOverwrittenBlobs()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    var container = await host.Storage.CreateContainerAsync("space");
    var contents = new Dictionary<string, byte[]>();
    for (var index = 0; index < 24; ++index)
    {
      var name = $"b{index:D2}";
      contents[name] = Bytes(MiB, index);
      await container.UploadAsync(name, contents[name]);
    }
    var directory = host.ContainerDirectory("space");
    Assert.That(Directory.GetFiles(directory, "*.volume"), Has.Length.EqualTo(4));
    var store = host.Store("space");
    await TestServer.WaitUntilAsync(() => Enumerable.Range(1, 3).All(number => store.Core.Volumes.Find(number).State == BlobVolumeState.Sealed));
    var kept = new[] { "b00", "b08", "b16", "b23" };
    foreach (var name in contents.Keys.Except(kept).ToArray())
    {
      if (name == "b01")
        await container.UploadAsync(name, contents[name] = Bytes(1000, 99));
      else
      {
        await container.DeleteAsync(name);
        contents.Remove(name);
      }
    }
    var before = await container.GetStatisticsAsync();

    // A download of a blob in a volume compaction retires reads its version to its end.
    var reading = await container.DownloadAsync("b00");
    var start = new byte[100];
    await reading.Content.ReadExactlyAsync(start);

    await host.Database.RunRoundAsync(default);
    Assert.That(Enumerable.Range(1, 3).Select(number => store.Core.Volumes.Find(number).State), Is.All.EqualTo(BlobVolumeState.Retired));
    await Task.Delay(host.Lease * 1.5);
    await host.Database.RunRoundAsync(default);
    await TestServer.WaitUntilAsync(() => Directory.GetFiles(directory, "*.volume").Length == 2);
    Assert.That(Directory.GetFiles(directory, "*.volume").Select(Path.GetFileName), Is.EquivalentTo(new[] { "0000000001.volume", "0000000004.volume" }));

    using var rest = new MemoryStream();
    await reading.Content.CopyToAsync(rest);
    await reading.DisposeAsync();
    Assert.That(start.Concat(rest.ToArray()).ToArray(), Is.EqualTo(contents["b00"]));
    await TestServer.WaitUntilAsync(async () =>
    {
      await host.Database.RunRoundAsync(default);
      return Directory.GetFiles(directory, "*.volume").Length == 1;
    });
    Assert.That(Directory.GetFiles(directory, "*.volume").Select(Path.GetFileName), Is.EqualTo(new[] { "0000000004.volume" }));
    var after = await container.GetStatisticsAsync();
    Assert.That(after.Blobs, Is.EqualTo(before.Blobs));
    Assert.That(after.Bytes, Is.EqualTo(before.Bytes));
    Assert.That(after.StoredBytes, Is.LessThan(before.StoredBytes / 3));
    foreach (var (name, content) in contents)
      Assert.That(await DownloadAsync(container, name), Is.EqualTo(content), name);

    await host.RestartAsync();
    container = await host.Storage.GetContainerAsync("space");
    foreach (var (name, content) in contents)
      Assert.That(await DownloadAsync(container, name), Is.EqualTo(content), name);
  }

  [Test]
  public async Task CompactionFindsTheExtentsThatLeftoverBytesHideFromItsWalk()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    var container = await host.Storage.CreateContainerAsync("hidden");
    await container.UploadAsync("dead", Bytes(MiB, 1));
    var live = Bytes(MiB, 2);
    await container.UploadAsync("live", live);
    for (var index = 0; index < 6; ++index)
      await container.UploadAsync($"filler{index}", Bytes(MiB, 10 + index));
    await container.DeleteAsync("dead");
    for (var index = 0; index < 6; ++index)
      await container.DeleteAsync($"filler{index}");
    var store = host.Store("hidden");
    await TestServer.WaitUntilAsync(() => store.Core.Volumes.Find(1).State == BlobVolumeState.Sealed);
    var directory = host.ContainerDirectory("hidden");
    await host.StopAsync();

    // A header that checks out, as a write that did not complete can leave, claims bytes past the live extent.
    var first = Path.Combine(directory, "0000000001.volume");
    var decoy = BlobExtentFormat.CreateHeader(BlobKeys.OfBlob("decoy"), Guid.NewGuid(), 0, new byte[2 * MiB]);
    await using (var file = new FileStream(first, FileMode.Open, FileAccess.Write))
    {
      file.Position = BlobVolume.HeaderSize;
      await file.WriteAsync(decoy);
    }
    await host.StartAgainAsync();

    await host.Database.RunRoundAsync(default);
    Assert.That(host.Store("hidden").Core.Volumes.Find(1).State, Is.EqualTo(BlobVolumeState.Retired));
    await Task.Delay(host.Lease * 1.5);
    await host.Database.RunRoundAsync(default);
    await TestServer.WaitUntilAsync(() => !File.Exists(first));
    container = await host.Storage.GetContainerAsync("hidden");
    Assert.That(await DownloadAsync(container, "live"), Is.EqualTo(live));
  }

  [Test]
  public async Task StatisticsCountBlobsBytesAndTraffic()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var storage = host.Storage;
    var first = await storage.CreateContainerAsync("first");
    var second = await storage.CreateContainerAsync("second");
    await first.UploadAsync("a", Bytes(1000, 1));
    await first.UploadAsync("b", Bytes(2 * MiB, 2));
    await first.UploadAsync("b", Bytes(MiB, 3));
    await first.DeleteAsync("a");
    await second.UploadAsync("c", Bytes(5 * MiB, 4));
    await DownloadAsync(second, "c");
    await DownloadAsync(second, "c", new BlobDownloadOptions { Offset = MiB, Length = 100 });

    var statistics = await first.GetStatisticsAsync();
    Assert.That(statistics.Container, Is.EqualTo("first"));
    Assert.That(statistics.Blobs, Is.EqualTo(1));
    Assert.That(statistics.Bytes, Is.EqualTo(MiB));
    Assert.That(statistics.Uploads, Is.EqualTo(3));
    Assert.That(statistics.Deletes, Is.EqualTo(1));
    Assert.That(statistics.BytesWritten, Is.EqualTo(3 * MiB + 1000));
    Assert.That(statistics.StoredBytes, Is.GreaterThanOrEqualTo(3 * MiB));

    var other = await second.GetStatisticsAsync();
    Assert.That(other.Downloads, Is.EqualTo(2));
    Assert.That(other.BytesRead, Is.EqualTo(5 * MiB + 100));

    var total = await storage.GetServerStatisticsAsync();
    Assert.That(total.Containers, Is.EqualTo(2));
    Assert.That(total.Bytes, Is.EqualTo(6 * MiB));
    Assert.That(total.BytesRead, Is.EqualTo(5 * MiB + 100));
    Assert.That(total.BytesWritten, Is.EqualTo(8 * MiB));
    Assert.That(total.StoredBytes, Is.GreaterThanOrEqualTo(8 * MiB));
  }

  [Test]
  public async Task AConnectionHoldsAtMostItsUploads()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, maxUploads: 1);
    var container = await host.Storage.CreateContainerAsync("uploads");
    var upload = await container.BeginUploadAsync("blob");
    var held = Bytes(6 * MiB, 21);
    var gated = new GatedStream(held, 4 * MiB);
    var first = upload.UploadPartAsync(1, gated);
    await gated.Reached;

    var refused = Bytes(5 * MiB, 22);
    await Assert.ThrowsAsync<InvalidOperationException>(() => upload.UploadPartAsync(2, refused));
    // A part in one request holds no upload.
    await upload.UploadPartAsync(3, Bytes(MiB, 23));

    gated.Release();
    await first;
    await upload.UploadPartAsync(2, refused);
    await upload.CompleteAsync();
    Assert.That(await DownloadAsync(container, "blob"), Is.EqualTo(held.Concat(refused).Concat(Bytes(MiB, 23)).ToArray()));
  }

  [Test]
  public async Task ADownloadOfABlobWhoseVolumeIsGoneFailsAsCorrupt()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var container = await host.Storage.CreateContainerAsync("lost");
    await container.UploadAsync("doc", Bytes(MiB, 31));
    var directory = host.ContainerDirectory("lost");
    await host.StopAsync();
    foreach (var file in Directory.GetFiles(directory, "*.volume"))
      File.Delete(file);
    await host.StartAgainAsync();

    container = await host.Storage.GetContainerAsync("lost");
    var download = await container.DownloadAsync("doc");
    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAllAsync(download));
  }

  [Test]
  public async Task CompactionLeavesTheVolumesOfAWriteBeforeItsRecordAlone()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, settings: SmallVolumes());
    await host.Storage.CreateContainerAsync("pending");
    var store = host.Store("pending");
    var writer = store.Core.Writer;
    var payload = Bytes(4 * MiB, 41);

    // A write's extent, with no record yet, in a volume that is full once the next extent goes to the volume after it.
    var holds = new BlobVolumeHolds();
    var written = await writer.AppendAsync(BlobExtentFormat.CreateHeader(BlobKeys.OfBlob("doc"), Guid.NewGuid(), 0, payload), payload, holds, default);
    await host.Server.Maintenance.CompactVolumesAsync();
    Assert.That(store.Core.Volumes.Find(written.Volume).State, Is.EqualTo(BlobVolumeState.Open));
    using (var other = new BlobVolumeHolds())
    {
      var next = await writer.AppendAsync(BlobExtentFormat.CreateHeader(BlobKeys.OfBlob("other"), Guid.NewGuid(), 0, payload), payload, other, default);
      Assert.That(next.Volume, Is.Not.EqualTo(written.Volume));
    }

    // The write holds its volume open, so compaction leaves it alone.
    await host.Database.RunRoundAsync(default);
    Assert.That(store.Core.Volumes.Find(written.Volume).State, Is.EqualTo(BlobVolumeState.Open));

    // Once the write ends, the volume is sealed, and compaction retires it, as no record points at it.
    holds.Dispose();
    await TestServer.WaitUntilAsync(() => store.Core.Volumes.Find(written.Volume).State == BlobVolumeState.Sealed);
    await host.Database.RunRoundAsync(default);
    Assert.That(store.Core.Volumes.Find(written.Volume).State, Is.EqualTo(BlobVolumeState.Retired));
  }

  static BlobStorageOptions SmallVolumes() => new()
  {
    VolumeSize = BlobStorageOptions.MinimumVolumeSize,
    CompactionInterval = TimeSpan.FromHours(1),
    DownloadLease = TestServer.TestLease
  };

  [Test]
  public async Task DisconnectWaitsForAnUploadLockWithoutBlockingOtherConnections()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files");
    var records = host.Store("files").Core.Records;
    await using var client = await host.ConnectAsAsync("ops", "ops-secret-0123456789");
    var remote = await client.GetContainerAsync("files");
    using var gated = new GatedStream(new byte[WireBlobs.MaximumPieceBytes + 1], WireBlobs.MaximumPieceBytes);
    var pending = remote.UploadAsync("interrupted", gated);
    try
    {
      await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10));
      byte[] key;
      using (var rows = records.CreateIterator())
      {
        rows.Seek(BlobKeys.EveryUpload.Lower);
        Assert.That(rows.Next() && BlobKeys.EveryUpload.Contains(rows.CurrentKey), Is.True);
        key = rows.CurrentKey.ToArray();
      }
      using (await records.LockAsync(key))
      {
        await client.DisposeAsync();
        await TestServer.WaitUntilAsync(() => host.Server.ConnectionCount == 1);
        Assert.That(records.TryGet(key, out _), Is.True);
        Assert.That((await files.ListAsync()).Blobs, Is.Empty);
      }
      await TestServer.WaitUntilAsync(() => !records.TryGet(key, out _));
    }
    finally
    {
      gated.Release();
      await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
    Assert.That(pending.IsFaulted || pending.IsCanceled, Is.True);
  }

  [TestCase(true)]
  [TestCase(false)]
  public async Task OpenTransfersCanSendRemainingPiecesDuringDrain(bool append)
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files");
    var bytes = Bytes(4 * MiB + 1, 23);
    using var gated = new GatedStream(bytes, 4 * MiB);
    var timeout = TimeSpan.FromSeconds(10);
    using var deadline = new CancellationTokenSource(timeout);
    var write = append ? files.AppendAsync("held", gated, cancellationToken: deadline.Token)
        : files.UploadAsync("held", gated, cancellationToken: deadline.Token);
    await gated.Reached.WaitAsync(timeout);
    var drain = host.Server.DrainAsync(timeout);
    await Task.Delay(60);
    Assert.That(drain.IsCompleted, Is.False);
    gated.Release();
    await write.WaitAsync(timeout);
    Assert.That(await drain.WaitAsync(timeout), Is.Zero);
    await host.RestartAsync();
    var saved = await DownloadAsync(await host.Storage.GetContainerAsync("files"), "held");
    Assert.That(bytes.AsSpan().SequenceEqual(saved));
  }

  [Test]
  public async Task AppendInPiecesCanFinishWhileTheOnlyGeneralHandlerWaitsForItsTurn()
  {
    await using var host = await TestServer.StartAsync(DataDirectory, maxHandlers: 1);
    var files = await host.Storage.CreateContainerAsync("files");
    var timeout = TimeSpan.FromSeconds(10);
    using var gated = new GatedStream(new byte[WireBlobs.MaximumPieceBytes + 1], WireBlobs.MaximumPieceBytes);
    using var deadline = new CancellationTokenSource(timeout);
    var first = files.AppendAsync("log", gated, cancellationToken: deadline.Token);
    await gated.Reached.WaitAsync(timeout);
    // The first writer owns the append turn. Its final piece and commit must
    // bypass the second writer waiting in the general handler.
    var second = files.AppendAsync("log", new byte[] { 42 }, cancellationToken: deadline.Token);
    await host.Storage.Maintenance.GetStatusAsync(deadline.Token);
    gated.Release();
    var sizes = await Task.WhenAll(first, second).WaitAsync(timeout);
    Assert.That(sizes[0].Size, Is.EqualTo(WireBlobs.MaximumPieceBytes + 1));
    Assert.That(sizes[1].Size, Is.EqualTo(sizes[0].Size + 1));
  }

  /// <summary>A stream that reads its bytes up to a position, then waits there until it is released.</summary>
  sealed class GatedStream(byte[] content, int gateAt) : Stream
  {
    readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int position;

    internal Task Reached => reached.Task;

    internal void Release() => released.TrySetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new AssertionException("Upload must read the gated stream asynchronously.");

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      if (position == gateAt)
      {
        reached.TrySetResult();
        await released.Task.WaitAsync(cancellationToken);
      }
      var end = position < gateAt ? gateAt : content.Length;
      var read = Math.Min(buffer.Length, end - position);
      content.AsSpan(position, read).CopyTo(buffer.Span);
      position += read;
      return read;
    }
  }

  /// <summary>A stream of bytes that reads a little at a time, cannot seek, and can fail at a position.</summary>
  sealed class TrickleStream(byte[] content, int most, int failAt = -1) : Stream
  {
    int position;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
      if (failAt >= 0 && position >= failAt)
        throw new IOException("The source failed.");
      var read = Math.Min(Math.Min(count, most), content.Length - position);
      content.AsSpan(position, read).CopyTo(buffer.AsSpan(offset));
      position += read;
      return read;
    }
  }
}
