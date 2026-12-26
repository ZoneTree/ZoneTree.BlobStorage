using System.Reflection;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class BlobDownloadManyTests
{
  const int Limit = WireBlobs.MaximumReplyBytes;
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("download-many-");

  [TearDown]
  public void Delete() => root.Delete(true);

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

  static async Task<List<(string Name, byte[] Bytes)>> ReadManyAsync(IBlobContainer files, IEnumerable<string> names)
  {
    var read = new List<(string, byte[])>();
    await foreach (var (name, download) in files.DownloadManyAsync(names))
      read.Add((name, download == null ? null : await ReadAllAsync(download)));
    return read;
  }

  /// <summary>Flips a byte of a blob's payload in the container's only volume, while the server is stopped.</summary>
  static async Task DamageAsync(TestServer host, string container, byte[] content, int at)
  {
    var volume = Directory.GetFiles(host.ContainerDirectory(container), "*.volume").Single();
    await host.StopAsync();
    var bytes = await File.ReadAllBytesAsync(volume);
    bytes[bytes.AsSpan().IndexOf(content.AsSpan(0, 1000)) + at] ^= 0xFF;
    await File.WriteAllBytesAsync(volume, bytes);
    await host.StartAgainAsync();
  }

  [TestCase(0)]
  [TestCase(4096)]
  [TestCase(4097)]
  [TestCase(65536)]
  [TestCase(65537)]
  [TestCase(200_001)]
  [TestCase(Limit)]
  [TestCase(Limit + 1)]
  public async Task ADownloadThatFitsAReplyTakesNoLease(int size)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(size, size);
    await files.UploadAsync("blob", content);
    var leases = host.Store("files").Core.Leases;
    await using (var download = await files.DownloadAsync("blob"))
    {
      Assert.That(leases.Count, Is.EqualTo(size > Limit ? 1 : 0));
      Assert.That(await ReadAllAsync(download), Is.EqualTo(content));
    }
    foreach (var (offset, length) in new[] { (0, 1), (size / 2, 10), (size / 3, size / 2), (Math.Max(0, size - 70_000), 70_000), (size, 5) })
    {
      var range = await files.DownloadAsync("blob", new() { Offset = offset, Length = length });
      Assert.That(await ReadAllAsync(range), Is.EqualTo(content.Skip(offset).Take(length)), $"{length} bytes at {offset}");
    }
  }

  [Test]
  public async Task ABatchReturnsEachBlobInTheOrderOfItsNames()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var stored = new Dictionary<string, byte[]>();
    foreach (var size in new[] { 0, 1, 4096, 4097, 65536, 65537, Limit, Limit + 1, 3_000_000 })
    {
      var content = stored[$"size-{size}"] = Bytes(size, size);
      await files.UploadAsync($"size-{size}", content, new BlobUploadOptions { ContentType = $"test/{size}" });
    }
    stored["log"] = Bytes(3000, 1);
    await files.AppendAsync("log", stored["log"].AsMemory(0, 1000));
    await files.AppendAsync("log", stored["log"].AsMemory(1000));
    stored["parts"] = Bytes(20_000, 2);
    var upload = await files.BeginUploadAsync("parts");
    await upload.UploadPartAsync(1, stored["parts"].AsMemory(0, 12_000));
    await upload.UploadPartAsync(2, stored["parts"].AsMemory(12_000));
    await upload.CompleteAsync();
    var before = await files.GetStatisticsAsync();

    // Every blob comes twice, and names without a blob stand between them.
    var names = stored.Keys.SelectMany(name => new[] { name, "missing/" + name }).Concat(stored.Keys.Reverse()).ToArray();
    var at = 0;
    await foreach (var (name, download) in files.DownloadManyAsync(names))
    {
      Assert.That(name, Is.EqualTo(names[at++]));
      if (!stored.TryGetValue(name, out var content))
      {
        Assert.That(download, Is.Null);
        continue;
      }
      var expected = await files.GetPropertiesAsync(name);
      var properties = download.Properties;
      Assert.That((properties.Container, properties.Name, properties.Size, properties.ContentType, properties.Checksum, properties.VersionTag),
          Is.EqualTo((expected.Container, expected.Name, expected.Size, expected.ContentType, expected.Checksum, expected.VersionTag)));
      Assert.That((download.Offset, download.Length), Is.EqualTo((0L, (long)content.Length)));
      Assert.That(await ReadAllAsync(download), Is.EqualTo(content), name);
    }
    Assert.That(at, Is.EqualTo(names.Length));
    var after = await files.GetStatisticsAsync();
    Assert.That(after.Downloads - before.Downloads, Is.EqualTo(2 * stored.Count));
    Assert.That(after.BytesRead - before.BytesRead, Is.EqualTo(2 * stored.Values.Sum(content => (long)content.Length)));
    Assert.That(await ReadManyAsync(files, []), Is.Empty);
  }

  [Test]
  public async Task BatchesThatReachTheirLimitGoOnWhereTheyEnded()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    // Tiny blobs make the reader ask for many names at once. The large ones after them then overrun the replies.
    var names = Enumerable.Range(0, 3000).Select(i => $"{i:D5}").ToArray();
    var large = Bytes(200_000, 9);
    byte[] ContentOf(int i) => i < 2000 ? BitConverter.GetBytes(i) : [.. BitConverter.GetBytes(i), .. i % 10 == 0 ? large : []];
    await Parallel.ForAsync(0, names.Length, async (i, token) => await files.UploadAsync(names[i], ContentOf(i), cancellationToken: token));
    var at = 0;
    await foreach (var (name, download) in files.DownloadManyAsync(names))
    {
      Assert.That(name, Is.EqualTo(names[at]));
      Assert.That((await ReadAllAsync(download)).AsSpan().SequenceEqual(ContentOf(at)), Is.True, name);
      ++at;
    }
    Assert.That(at, Is.EqualTo(names.Length));
  }

  [Test]
  public async Task ADamagedBlobFailsItsOwnReadAndNoOther()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var names = Enumerable.Range(0, 5).Select(i => $"blob{i}").ToArray();
    for (var i = 0; i < names.Length; ++i)
      await files.UploadAsync(names[i], Bytes(100_000, i));
    await DamageAsync(host, "files", Bytes(100_000, 2), 70_000);
    files = await host.Storage.GetContainerAsync("files");

    var at = 0;
    await foreach (var (_, download) in files.DownloadManyAsync(names))
    {
      if (at == 2)
        await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAllAsync(download));
      else
        Assert.That(await ReadAllAsync(download), Is.EqualTo(Bytes(100_000, at)));
      ++at;
    }
    Assert.That(at, Is.EqualTo(names.Length));
    await Assert.ThrowsAsync<BlobCorruptionException>(async () => await ReadAllAsync(await files.DownloadAsync("blob2")));
  }

  [Test]
  public async Task AnEnumerationThatEndsEarlyLeavesItsDownloadsReadableAndNothingElse()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var names = Enumerable.Range(0, 1000).Select(i => $"{i:D4}").ToArray();
    await Parallel.ForAsync(0, names.Length, async (i, token) => await files.UploadAsync(names[i], Bytes(5000, i), cancellationToken: token));
    // The protocol's types are in both assemblies, so the client's internals are not visible to tests.
    var budget = (SemaphoreSlim)typeof(ZoneTreeBlobClient).GetProperty("BatchesAhead", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host.Storage);
    var places = budget.CurrentCount;
    var kept = new List<BlobDownload>();
    await foreach (var (_, download) in files.DownloadManyAsync(names))
    {
      kept.Add(download);
      if (kept.Count == 100)
        break;
    }
    Assert.That(budget.CurrentCount, Is.EqualTo(places));
    // Later replies would overwrite buffers returned too early.
    Assert.That(await ReadManyAsync(files, names), Has.Count.EqualTo(names.Length));
    for (var i = 0; i < kept.Count; ++i)
      Assert.That(await ReadAllAsync(kept[i]), Is.EqualTo(Bytes(5000, i)));

    using var cancelled = new CancellationTokenSource();
    var read = 0;
    await Assert.CatchAsync<OperationCanceledException>(async () =>
    {
      await foreach (var (_, download) in files.DownloadManyAsync(names, cancelled.Token))
      {
        await download.DisposeAsync();
        if (++read == 10)
          await cancelled.CancelAsync();
      }
    });
    Assert.That(read, Is.EqualTo(10));
    Assert.That(budget.CurrentCount, Is.EqualTo(places));
    Assert.That(host.Store("files").Core.Leases.Count, Is.Zero);
  }

  [Test]
  public async Task ManyBatchDownloadsAtOnceStayWithinTheRequestsOfTheirConnection()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var names = Enumerable.Range(0, 700).Select(i => $"{i:D4}").ToArray();
    await Parallel.ForAsync(0, names.Length, async (i, token) => await files.UploadAsync(names[i], BitConverter.GetBytes(i), cancellationToken: token));
    var all = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => ReadManyAsync(files, names)));
    foreach (var read in all)
      Assert.That(read.Select(item => BitConverter.ToInt32(item.Bytes)), Is.EqualTo(Enumerable.Range(0, names.Length)));
  }

  [Test]
  public async Task ABatchDownloadReportsWhatStopsIt()
  {
    await using var host = await TestServer.StartAsync(root.FullName, user: "alice");
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions
    {
      Permissions = new()
      {
        Everyone = BlobPermissions.None,
        Principals = new Dictionary<string, BlobPermissions> { ["alice"] = BlobPermissions.All, ["bob"] = BlobPermissions.Write }
      }
    });
    await files.UploadAsync("a", Bytes(10, 1));
    Assert.Throws<ArgumentNullException>(() => files.DownloadManyAsync(null));
    await Assert.ThrowsAsync<ArgumentNullException>(() => ReadManyAsync(files, ["a", null]));
    await using var bob = await host.ConnectAsAsync("bob", "bob-secret-0123456789");
    var bobs = await bob.GetContainerAsync("files");
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ReadManyAsync(bobs, ["a"]));
    await host.Storage.DeleteContainerAsync("files");
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => ReadManyAsync(files, ["a"]));
  }

  [Test]
  public async Task ABlobWithTheLongestPropertiesFitsABatch()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(Limit, 5);
    // Each name is one char of three bytes, so the names and the lengths around them take the most bytes there can be.
    var options = new BlobUploadOptions
    {
      ContentType = new string('\u4e00', BlobNames.MaximumContentTypeLength),
      Metadata = Enumerable.Range(0, BlobNames.MaximumMetadataLength).ToDictionary(i => ((char)('\u4e00' + i)).ToString(), _ => "")
    };
    await files.UploadAsync("blob", content, options);
    using (var output = WireOutput.Take())
    {
      Assert.That(host.Store("files").Downloads.WriteEntry(output, "blob"), Is.EqualTo(Limit), "The entry must hold the blob's bytes.");
      Assert.That(output.Written.Length, Is.LessThanOrEqualTo(WireBlobs.MaximumEntryBytes));
    }
    await foreach (var (_, download) in files.DownloadManyAsync(["blob", "blob"]))
    {
      Assert.That(download.Properties.ContentType, Is.EqualTo(options.ContentType));
      Assert.That(download.Properties.Metadata.OrderBy(entry => entry.Key, StringComparer.Ordinal).SequenceEqual(options.Metadata), Is.True);
      Assert.That((await ReadAllAsync(download)).AsSpan().SequenceEqual(content), Is.True);
    }
  }

  [Test]
  public async Task TheServerRefusesABatchOfTooManyNames()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    // The client never asks for so many, so the test calls the request below its own limit.
    var type = typeof(ZoneTreeBlobClient).Assembly.GetType("ZoneTree.BlobStorage.Client.BlobBatchReader", throwOnError: true);
    var reader = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [files], null);
    Task RequestAsync(int count) => (Task)type.GetMethod("RequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        .Invoke(reader, [new ArraySegment<string>(Enumerable.Repeat("name", count).ToArray()), CancellationToken.None]);
    await RequestAsync(WireBlobs.MaximumBatchNames);
    var error = await Assert.CatchAsync(() => RequestAsync(WireBlobs.MaximumBatchNames + 1));
    TestContext.Out.WriteLine($"{error.GetType()}: {error.Message}");
    Assert.That(error, Is.InstanceOf<InvalidDataException>());
    Assert.That(await ReadManyAsync(files, ["name"]), Has.Count.EqualTo(1), "The connection stays usable.");
  }

  sealed class GatedStream : MemoryStream
  {
    internal readonly TaskCompletionSource Entered = new(), Released = new();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
      Entered.SetResult();
      await Released.Task;
      await base.WriteAsync(buffer, cancellationToken);
    }
  }

  [Test]
  public async Task DisposingADownloadDuringACopyKeepsItsBytesUntilTheCopyEnds()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(50_000, 3);
    await files.UploadAsync("blob", content);
    var download = await files.DownloadAsync("blob");
    Assert.That(download.Content.ReadByte(), Is.EqualTo(content[0]));
    using var gated = new GatedStream();
    var copy = download.Content.CopyToAsync(gated);
    await gated.Entered.Task;
    Assert.Throws<InvalidOperationException>(() => download.Content.ReadByte());
    await download.DisposeAsync();
    await download.DisposeAsync();
    // These downloads take the pooled buffers there are.
    for (var i = 0; i < 20; ++i)
      await ReadAllAsync(await files.DownloadAsync("blob", new() { Offset = i + 1 }));
    gated.Released.SetResult();
    await copy;
    Assert.That(gated.ToArray(), Is.EqualTo(content.Skip(1)));
    Assert.Throws<ObjectDisposedException>(() => download.Content.ReadByte());
  }
}
