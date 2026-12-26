using System.Reflection;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class BlobUploadManyTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("upload-many-");

  [TearDown]
  public void Delete() => root.Delete(true);

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name)
  {
    await using var download = await container.DownloadAsync(name);
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    return memory.ToArray();
  }

  // The protocol's types are in both assemblies, so the client's internals are not visible to tests.
  static SemaphoreSlim BudgetOf(ZoneTreeBlobClient client)
      => (SemaphoreSlim)typeof(ZoneTreeBlobClient).GetProperty("BatchesAhead", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(client);

  [TestCase(SynchronousMode.Normal)]
  [TestCase(SynchronousMode.Full)]
  public async Task BlobsOfEverySizeAreStoredInTheOrderGivenAndSurviveARestart(SynchronousMode mode)
  {
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = mode });
    var files = await host.Storage.CreateContainerAsync("files");
    var sizes = new[] { 0, 1, 4096, 4097, 65536, 65537, 256 * 1024, 256 * 1024 + 1, 5_000_000, 7 };
    var blobs = sizes.Select((size, i) => new BlobUploadContent($"blob{i}", Bytes(size, i), new BlobUploadOptions
    {
      ContentType = $"test/{i}",
      Metadata = new Dictionary<string, string> { ["index"] = $"{i}" }
    })).ToArray();
    var stored = await files.UploadManyAsync(blobs);
    Assert.That(stored.Select(properties => properties.Name), Is.EqualTo(blobs.Select(blob => blob.Name)));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Uploads), Is.EqualTo(((long)sizes.Length, (long)sizes.Length)));
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    for (var i = 0; i < blobs.Length; ++i)
    {
      var properties = await files.GetPropertiesAsync(blobs[i].Name);
      var given = stored[i];
      Assert.That((given.Container, given.Size, given.VersionTag, given.ContentType, given.Checksum, given.CreatedAt, given.LastModified),
          Is.EqualTo((properties.Container, properties.Size, properties.VersionTag, properties.ContentType, properties.Checksum,
              properties.CreatedAt, properties.LastModified)));
      Assert.That((properties.ContentType, properties.Metadata["index"], given.Metadata["index"]), Is.EqualTo(($"test/{i}", $"{i}", $"{i}")));
      Assert.That((await ReadAsync(files, blobs[i].Name)).AsSpan().SequenceEqual(blobs[i].Content.Span), Is.True, blobs[i].Name);
    }
    Assert.That(await files.UploadManyAsync([]), Is.Empty);
  }

  [Test]
  public async Task ManyBlobsReadBackAsABatch()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    // More names than a request holds, and enough bytes for many requests.
    const int Count = 12_000;
    byte[] ContentOf(int i) => Bytes(i % 100 == 0 ? 20_000 : i % 50, i);
    var stored = await files.UploadManyAsync(Enumerable.Range(0, Count).Select(i => new BlobUploadContent($"{i:D5}", ContentOf(i))));
    Assert.That(stored, Has.Count.EqualTo(Count));
    var at = 0;
    await foreach (var (name, download) in files.DownloadManyAsync(stored.Select(properties => properties.Name)))
    {
      await using (download)
      {
        using var memory = new MemoryStream();
        await download.Content.CopyToAsync(memory);
        Assert.That(memory.ToArray().AsSpan().SequenceEqual(ContentOf(at++)), Is.True, name);
      }
    }
    Assert.That(at, Is.EqualTo(Count));
  }

  [Test]
  public async Task ABlobThatFailsKeepsNoOtherFromBeingStored()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("small", Bytes(10, 1));
    await files.UploadAsync("large", Bytes(10, 1));
    var create = new BlobUploadOptions { Conditions = BlobConditions.CreateOnly };
    BlobUploadContent[] blobs =
    [
      new("a", Bytes(100, 2)), new("small", Bytes(100, 3), create), new("", Bytes(100, 4)), new(null, Bytes(100, 4)),
      new("b", Bytes(100_000, 5)), new("large", Bytes(1_000_000, 6), create), new("c", Bytes(1_000_000, 7))
    ];
    var error = await Assert.ThrowsAsync<BlobUploadManyException>(() => files.UploadManyAsync(blobs));
    Assert.That(error.Results.Select(result => result.Name), Is.EqualTo(blobs.Select(blob => blob.Name)));
    Assert.That(error.Results.Select(result => result.Error?.GetType()), Is.EqualTo(new[]
    {
      null, typeof(BlobConditionFailedException), typeof(ArgumentException), typeof(ArgumentException),
      null, typeof(BlobConditionFailedException), null
    }));
    Assert.That(error.Message, Does.StartWith("4 of 7 blobs were not uploaded. The first is 'small'"));
    foreach (var (result, blob) in error.Results.Zip(blobs))
    {
      Assert.That(result.Properties == null, Is.EqualTo(result.Error != null));
      if (result.Error == null)
        Assert.That(await ReadAsync(files, blob.Name), Is.EqualTo(blob.Content.ToArray()));
    }
    Assert.That((await files.GetPropertiesAsync("small")).Size, Is.EqualTo(10));
    Assert.That(BudgetOf(host.Storage).CurrentCount, Is.EqualTo(16));
  }

  [Test]
  public async Task AQuotaAdmitsTheBlobsItHasRoomFor()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await host.Storage.SetContainerQuotaAsync("files", new BlobContainerQuota { MaximumBlobs = 30 });
    var error = await Assert.ThrowsAsync<BlobUploadManyException>(() => files.UploadManyAsync(
        Enumerable.Range(0, 100).Select(i => new BlobUploadContent($"{i}", Bytes(i % 2 == 0 ? 10 : 10_000, i)))));
    Assert.That(error.Results.Count(result => result.Error is BlobQuotaExceededException), Is.EqualTo(70));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(30));
  }

  [Test]
  public async Task AnOverwriteKeepsTheVersionBefore()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    var first = await files.UploadManyAsync([new("a", Bytes(10, 1)), new("b", Bytes(10_000, 2))]);
    await files.UploadManyAsync([new("a", Bytes(10, 3)), new("b", Bytes(10_000, 4))]);
    for (var i = 0; i < 2; ++i)
      Assert.That((await files.GetPropertiesAsync(first[i].Name, first[i].VersionTag)).Checksum, Is.EqualTo(first[i].Checksum));
  }

  [Test]
  public async Task WhatStopsABatchUploadLeavesTheConnectionUsable()
  {
    await using var host = await TestServer.StartAsync(root.FullName, user: "alice");
    var files = await host.Storage.CreateContainerAsync("files", new()
    {
      Permissions = new()
      {
        Everyone = BlobPermissions.None,
        Principals = new Dictionary<string, BlobPermissions> { ["alice"] = BlobPermissions.All, ["bob"] = BlobPermissions.Read }
      }
    });
    IEnumerable<BlobUploadContent> Blobs(int count, Action<int> each = null) => Enumerable.Range(0, count).Select(i =>
    {
      each?.Invoke(i);
      return new BlobUploadContent($"{i}", new byte[50_000]);
    });
    Assert.Throws<ArgumentNullException>(() => files.UploadManyAsync(null));
    await using (var bob = await host.ConnectAsAsync("bob", "bob-secret-0123456789"))
    {
      var bobs = await bob.GetContainerAsync("files");
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bobs.UploadManyAsync(Blobs(200)));
      Assert.That(BudgetOf(bob).CurrentCount, Is.EqualTo(16));
    }
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.Zero);

    await Assert.ThrowsAsync<InvalidOperationException>(() => files.UploadManyAsync(Blobs(200,
        i => { if (i == 150) throw new InvalidOperationException("The source failed."); })));
    using var cancelled = new CancellationTokenSource();
    await Assert.CatchAsync<OperationCanceledException>(() => files.UploadManyAsync(Blobs(200, i => { if (i == 150) cancelled.Cancel(); }), cancelled.Token));
    Assert.That(BudgetOf(host.Storage).CurrentCount, Is.EqualTo(16));
    Assert.That(await files.UploadManyAsync(Blobs(200)), Has.Count.EqualTo(200));

    await host.Storage.DeleteContainerAsync("files");
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => files.UploadManyAsync(Blobs(200)));
  }

  [Test]
  public async Task ManyBatchUploadsAtOnceStayWithinTheRequestsOfTheirConnection()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await Task.WhenAll(Enumerable.Range(0, 200).Select(worker => files.UploadManyAsync(
        Enumerable.Range(0, 30).Select(i => new BlobUploadContent($"{worker}/{i}", Bytes(5000, worker * i))))));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(6000));
    Assert.That(await ReadAsync(files, "199/29"), Is.EqualTo(Bytes(5000, 199 * 29)));
  }

  [Test]
  public void ARequestOfTooManyOrBrokenEntriesIsMalformed()
  {
    using var output = WireOutput.Take();
    new WireUploadEntry("name", null, null, Bytes(10, 1)).Write(new FormatWriter(output));
    Assert.That(WireUploadEntry.ReadAll(1, output.Written).Single().Content.ToArray(), Is.EqualTo(Bytes(10, 1)));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(WireBlobs.MaximumBatchNames + 1, output.Written));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(-1, output.Written));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(2, output.Written));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(0, output.Written));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(1, output.Written[..^1]));
  }

  [Test]
  public async Task BytesThatFailTheirChecksumFailTheirBlobAlone()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    await host.Storage.CreateContainerAsync("files");
    var good = Bytes(10, 1);
    var outcomes = await host.Store("files").Writes.PutManyAsync(
        [new("bad", null, "0000000000000000", good), new("good", null, WireBlobs.ChecksumText(System.IO.Hashing.XxHash3.HashToUInt64(good)), good)], default);
    Assert.That(outcomes.Select(outcome => outcome.ErrorCode), Is.EqualTo(new[] { "corrupt", null }));
  }
}
