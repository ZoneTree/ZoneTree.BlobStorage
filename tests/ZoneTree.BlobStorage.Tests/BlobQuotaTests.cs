namespace ZoneTree.BlobStorage.Server.Tests;

[TestFixture]
[Parallelizable(ParallelScope.None)]
public sealed class BlobQuotaTests
{
  const int KiB = 1024;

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

  static BlobContainerOptions Bounded(long? bytes = null, long? blobs = null, bool versioning = false)
      => new() { Versioning = versioning, Quota = new BlobContainerQuota { MaximumBytes = bytes, MaximumBlobs = blobs } };

  static async Task<long> HeldAsync(IBlobContainer container)
  {
    var statistics = await container.GetStatisticsAsync();
    return statistics.Bytes + statistics.VersionBytes + statistics.UploadBytes;
  }

  static async Task<List<string>> NamesAsync(IBlobContainer container)
  {
    var names = new List<string>();
    await foreach (var item in container.EnumerateAsync())
      names.Add(item.Name);
    return names;
  }

  [Test]
  public async Task AWriteThatWouldPassTheBoundOnBytesFailsAndADeleteMakesRoom()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", Bounded(bytes: 100 * KiB));
    await files.UploadAsync("a", Bytes(40 * KiB, 1));
    await files.UploadAsync("b", Bytes(40 * KiB, 2));

    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("c", Bytes(40 * KiB, 3)));
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "a", "b" }));
    Assert.That(await HeldAsync(files), Is.EqualTo(80 * KiB));
    // An overwrite frees what it replaces: it fits while the new version does.
    await files.UploadAsync("b", Bytes(60 * KiB, 4));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("b", Bytes(61 * KiB, 5)));
    Assert.That(await HeldAsync(files), Is.EqualTo(100 * KiB));

    await files.DeleteAsync("a");
    await files.UploadAsync("c", Bytes(40 * KiB, 3));
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "b", "c" }));
    // A blob larger than a request goes in parts, which the bound holds too.
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("large", Bytes(9 * 1024 * KiB, 6)));
    Assert.That(await HeldAsync(files), Is.EqualTo(100 * KiB));
  }

  [Test]
  public async Task TheBoundOnBlobsCountsStagedBlobsAndNotEarlierVersions()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", Bounded(blobs: 2, versioning: true));
    for (var index = 0; index < 4; ++index)
      await files.UploadAsync("a", Bytes(KiB, index));
    var stage = await files.StageAsync(Bytes(KiB, 10));

    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("b", Bytes(KiB, 11)));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.StageAsync(Bytes(KiB, 12)));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.AppendAsync("log", Bytes(KiB, 13)));
    // A blob that is there takes its new versions.
    await files.UploadAsync("a", Bytes(KiB, 14));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Versions), Is.EqualTo((2L, 4L)));

    await files.DeleteAsync("a");
    await files.UploadAsync("b", Bytes(KiB, 11));
    Assert.That((await files.GetPropertiesAsync(stage.Reference)).Size, Is.EqualTo(KiB));
  }

  [Test]
  public async Task EarlierVersionsCountTowardTheBytesUntilTheyAreDeleted()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", Bounded(bytes: 100 * KiB, versioning: true));
    var first = await files.UploadAsync("a", Bytes(60 * KiB, 1));
    // The version it replaces stays, so an overwrite adds all its bytes.
    await files.UploadAsync("a", Bytes(30 * KiB, 2));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("a", Bytes(20 * KiB, 3)));
    Assert.That(await HeldAsync(files), Is.EqualTo(90 * KiB));

    Assert.That(await files.DeleteVersionAsync("a", first.VersionTag), Is.True);
    await files.UploadAsync("a", Bytes(20 * KiB, 3));
    Assert.That(await HeldAsync(files), Is.EqualTo(50 * KiB));
    // A delete keeps the version and adds a marker, which hold no more bytes.
    await files.DeleteAsync("a");
    Assert.That(await HeldAsync(files), Is.EqualTo(50 * KiB));
  }

  [Test]
  public async Task TheBytesOfAnUploadsPartsCountUntilItEndsAndAStoreThatOpensCountsThemAgain()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions
    {
      Quota = new BlobContainerQuota { MaximumBytes = 300 * KiB }
    });
    var upload = await files.BeginUploadAsync("big");
    await upload.UploadPartAsync(1, Bytes(100 * KiB, 1));
    await upload.UploadPartAsync(2, Bytes(100 * KiB, 2));
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.EqualTo(200 * KiB));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await upload.UploadPartAsync(3, Bytes(101 * KiB, 3)));
    // A part in place of another frees what it replaces.
    await upload.UploadPartAsync(2, Bytes(150 * KiB, 4));
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.EqualTo(250 * KiB));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("small", Bytes(51 * KiB, 5)));

    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.EqualTo(250 * KiB));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("small", Bytes(51 * KiB, 5)));

    // Completing adds nothing: the parts become the blob's.
    upload = await files.ResumeUploadAsync(upload.Id);
    await upload.CompleteAsync();
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Bytes, statistics.UploadBytes), Is.EqualTo((250L * KiB, 0L)));
    // An upload that is aborted frees its parts' bytes.
    var other = await files.BeginUploadAsync("other");
    await other.UploadPartAsync(1, Bytes(50 * KiB, 6));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("small", Bytes(KiB, 7)));
    await other.AbortAsync();
    await files.UploadAsync("small", Bytes(50 * KiB, 7));
    // A container as full as its quota allows begins no upload.
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.BeginUploadAsync("more"));
  }

  [Test]
  public async Task AppendsAndCopiesHoldToTheBounds()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", Bounded(bytes: 100 * KiB, blobs: 3));
    await files.AppendAsync("log", Bytes(40 * KiB, 1));
    await files.AppendAsync("log", Bytes(40 * KiB, 2));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.AppendAsync("log", Bytes(21 * KiB, 3)));
    Assert.That((await files.GetPropertiesAsync("log")).Size, Is.EqualTo(80 * KiB));
    await files.AppendAsync("log", Bytes(20 * KiB, 4));

    var other = await host.Storage.CreateContainerAsync("other");
    await other.UploadAsync("source", Bytes(10 * KiB, 5));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () =>
        await files.CopyAsync("source", "copy", new BlobCopyOptions { SourceContainer = "other" }));
    await files.DeleteAsync("log");
    await files.CopyAsync("source", "copy", new BlobCopyOptions { SourceContainer = "other" });
    Assert.That(await HeldAsync(files), Is.EqualTo(10 * KiB));
  }

  [Test]
  public async Task AQuotaChangesAtOnceAndOneBelowWhatTheContainerHoldsRefusesOnlyWhatAdds()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(50 * KiB, 1));
    await files.UploadAsync("b", Bytes(50 * KiB, 2));
    Assert.That((await host.Storage.GetContainerPropertiesAsync("files")).Quota, Is.Null);

    var quota = new BlobContainerQuota { MaximumBytes = 60 * KiB };
    await host.Storage.SetContainerQuotaAsync("files", quota);
    Assert.That((await host.Storage.GetContainerPropertiesAsync("files")).Quota, Is.EqualTo(quota));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("c", Bytes(KiB, 3)));
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("a", Bytes(51 * KiB, 4)));
    // What frees bytes goes on while the container holds more than its quota allows.
    await files.UploadAsync("a", Bytes(10 * KiB, 5));
    await files.DeleteAsync("b");
    await files.UploadAsync("c", Bytes(50 * KiB, 3));
    Assert.That(await HeldAsync(files), Is.EqualTo(60 * KiB));

    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.UploadAsync("d", Bytes(KiB, 6)));
    await host.Storage.SetContainerQuotaAsync("files", null);
    await files.UploadAsync("d", Bytes(KiB, 6));
    Assert.That((await host.Storage.GetContainerPropertiesAsync("files")).Quota, Is.Null);
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        await host.Storage.SetContainerQuotaAsync("files", new BlobContainerQuota { MaximumBlobs = -1 }));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        await host.Storage.CreateContainerAsync("bad", new BlobContainerOptions { Quota = new BlobContainerQuota { MaximumBytes = -1 } }));
  }

  [Test]
  public async Task WritesThatRunAtOnceNeverPassABound()
  {
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", Bounded(bytes: 10 * 10 * KiB));
    var puts = await Task.WhenAll(Enumerable.Range(0, 40).Select(async index =>
    {
      try
      {
        await files.UploadAsync($"blob-{index}", Bytes(10 * KiB, index));
        return true;
      }
      catch (BlobQuotaExceededException)
      {
        return false;
      }
    }));
    Assert.That(puts.Count(put => put), Is.EqualTo(10));
    Assert.That(await HeldAsync(files), Is.EqualTo(100 * KiB));

    var staging = await host.Storage.CreateContainerAsync("staging", Bounded(blobs: 7));
    var stages = await Task.WhenAll(Enumerable.Range(0, 30).Select(async index =>
    {
      try
      {
        await staging.StageAsync(Bytes(KiB, index));
        return true;
      }
      catch (BlobQuotaExceededException)
      {
        return false;
      }
    }));
    Assert.That(stages.Count(stage => stage), Is.EqualTo(7));
    Assert.That((await staging.GetStatisticsAsync()).Blobs, Is.EqualTo(7));
  }

  [Test]
  public async Task WritesInPiecesThatPassABoundAreRefusedAtTheirCommitAndChangeNothing()
  {
    const int MiB = 1024 * KiB;
    await using var host = await TestServer.StartAsync(DataDirectory);
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions
    {
      Quota = new BlobContainerQuota { MaximumBytes = 6 * MiB }
    });
    var first = Bytes(2 * MiB, 1);
    await files.AppendAsync("log", first);

    // An append larger than a request goes in pieces, whose size its begin does not know: its commit refuses it.
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await files.AppendAsync("log", Bytes(5 * MiB, 2)));
    Assert.That((await files.GetPropertiesAsync("log")).Size, Is.EqualTo(2 * MiB));
    Assert.That(await HeldAsync(files), Is.EqualTo(2 * MiB));
    await using (var download = await files.DownloadAsync("log"))
    {
      using var read = new MemoryStream();
      await download.Content.CopyToAsync(read);
      Assert.That(read.ToArray(), Is.EqualTo(first));
    }

    // So does a part in pieces, which its upload's record refuses.
    var upload = await files.BeginUploadAsync("big");
    await Assert.ThrowsAsync<BlobQuotaExceededException>(async () => await upload.UploadPartAsync(1, Bytes(5 * MiB, 3)));
    Assert.That((await files.GetStatisticsAsync()).UploadBytes, Is.Zero);
    await upload.UploadPartAsync(1, Bytes(4 * MiB, 4));
    Assert.That(await HeldAsync(files), Is.EqualTo(6 * MiB));
  }

  [Test]
  public async Task ACopyThatWritesFillTheRoomOfMeanwhileNeverPassesTheBoundAndLeavesNoPartCounted()
  {
    const int MiB = 1024 * KiB;
    await using var host = await TestServer.StartAsync(DataDirectory);
    var sources = await host.Storage.CreateContainerAsync("sources");
    // A blob larger than a request is made of parts, which the copy writes one by one before its record.
    await sources.UploadAsync("large", Bytes(20 * MiB, 1));
    var files = await host.Storage.CreateContainerAsync("files", Bounded(bytes: 25 * MiB));

    var copy = files.CopyAsync("large", "copy", new BlobCopyOptions { SourceContainer = "sources" });
    var puts = await Task.WhenAll(Enumerable.Range(0, 10).Select(async index =>
    {
      try
      {
        await files.UploadAsync($"small-{index}", Bytes(MiB, 10 + index));
        return true;
      }
      catch (BlobQuotaExceededException)
      {
        return false;
      }
    }));
    var copied = true;
    try
    {
      await copy;
    }
    catch (BlobQuotaExceededException)
    {
      copied = false;
    }

    var statistics = await files.GetStatisticsAsync();
    Assert.That(statistics.Bytes, Is.EqualTo((copied ? 20L * MiB : 0) + puts.Count(put => put) * (long)MiB));
    Assert.That(statistics.Bytes, Is.LessThanOrEqualTo(25 * MiB));
    // The parts a copy writes are its blob's, never an upload's, whether it committed or not.
    Assert.That(statistics.UploadBytes, Is.Zero);
    Assert.That(await NamesAsync(files), Has.Count.EqualTo((copied ? 1 : 0) + puts.Count(put => put)));
  }
}
