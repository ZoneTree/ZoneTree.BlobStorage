using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class StorageCoordinationTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("coordination-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task InlineReadsAndCopiesLeaveNoLeaseEntries()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var leases = host.Store("files").Core.Leases;
    await files.UploadAsync("a", "small"u8.ToArray());
    await files.CopyAsync("a", "b");
    for (var batch = 0; batch < 10; batch++)
      await Task.WhenAll(Enumerable.Range(0, 100).Select(async i =>
      {
        await using var download = await files.DownloadAsync(i % 2 == 0 ? "a" : "b");
        Assert.That(download.Content.ReadByte(), Is.EqualTo((int)'s'));
      }));
    Assert.That(leases.Count, Is.Zero);
  }

  [Test]
  public async Task MaintenanceExpiresAbandonedDownloadsEvenWithoutRetiredVolumesOrOrphans()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("data", new byte[WireBlobs.MaximumReplyBytes + 1]);
    var store = host.Store("files");
    var leases = store.Core.Leases;
    store.Downloads.Download(BlobKeys.OfBlob("data"), 0, -1, null, Guid.NewGuid());
    using (var backup = new BackupSource(store))
    {
      backup.Capture();
      Assert.That(leases.Count, Is.EqualTo(2));
      await Task.Delay(host.Lease + TimeSpan.FromMilliseconds(50));
      await host.Database.RunRoundAsync(default);
      Assert.That(leases.Count, Is.EqualTo(1));
      Assert.That(leases.TryRemoveVolume(backup.Files.Single().Number), Is.Null);
    }
    Assert.That(leases.Count, Is.Zero);
  }

  [Test]
  public async Task BackgroundMaintenanceGoesOnAfterItsSyncFailed()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new() { CompactionInterval = TimeSpan.FromMilliseconds(20) });
    var metadata = host.Database.Metadata;
    var syncs = metadata.Syncs;
    var failures = 0;
    metadata.Syncs = new FlushCoalescer(() =>
    {
      Interlocked.Increment(ref failures);
      throw new IOException("Injected sync failure");
    });
    await TestServer.WaitUntilAsync(() => Volatile.Read(ref failures) >= 2);
    metadata.Syncs = syncs;
    var rounds = Interlocked.Read(ref host.Database.Work.Rounds);
    await TestServer.WaitUntilAsync(() => Interlocked.Read(ref host.Database.Work.Rounds) >= rounds + 2);
  }

  [Test]
  public async Task CopyHoldsItsSourcePartsAndVolumesPastTheClientLeaseTimeout()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var source = await host.Storage.CreateContainerAsync("source");
    var target = await host.Storage.CreateContainerAsync("target");
    var payload = new byte[9000];
    new Random(7).NextBytes(payload);
    await source.AppendAsync("log", payload);
    var core = host.Store("source").Core;
    var version = core.Find(BlobKeys.OfBlob("log")).WriteId;
    var volume = core.Volumes.Snapshot().Single().Record.Number;
    Task copy;
    using (await host.Store("target").Core.Records.LockAsync(BlobKeys.OfBlob("copy")))
    {
      copy = target.CopyAsync("log", "copy", new BlobCopyOptions { SourceContainer = "source" });
      await TestServer.WaitUntilAsync(() => core.Leases.Count == 1 || copy.IsCompleted);
      await Task.Delay(host.Lease + TimeSpan.FromMilliseconds(50));
      core.Leases.Expire();
      Assert.That(copy.IsCompleted, Is.False);
      Assert.That(core.Leases.TryRemoveVersion(version), Is.Null);
      Assert.That(core.Leases.TryRemoveVolume(volume), Is.Null);
    }
    await copy.WaitAsync(TimeSpan.FromSeconds(10));
    Assert.That(core.Leases.Count, Is.Zero);
    await using var download = await target.DownloadAsync("copy");
    var result = new byte[payload.Length];
    await download.Content.ReadExactlyAsync(result);
    Assert.That(result.AsSpan().SequenceEqual(payload), Is.True);
  }

  [Test]
  public void RenewalsCountEachResourceOnceAndReclamationExcludesNewPins()
  {
    var registry = new BlobVolumeRegistry(null, "test");
    registry.Load(new(1, BlobVolumeState.Sealed, 4096, 4096, 0));
    registry.Load(new(2, BlobVolumeState.Sealed, 4096, 4096, 0));
    var leases = new BlobDownloadLeases(TimeSpan.FromMinutes(1), registry);
    var version = Guid.NewGuid();
    var a = Guid.NewGuid();
    var b = Guid.NewGuid();
    leases.Take(a, [version], [1]);
    leases.Take(a, [version, version], [1, 1, 2]);
    leases.Take(b, [version], [2]);
    leases.Release(a);
    leases.Release(a);
    Assert.That(leases.TryRemoveVolume(2), Is.Null);
    Assert.That(leases.TryRemoveVersion(version), Is.Null);
    using (var first = leases.TryRemoveVolume(1))
    {
      Assert.That(first, Is.Not.Null);
      Assert.Throws<BlobNotFoundException>(() => leases.Take(a, [version], [2, 1]));
      Assert.That(leases.Count, Is.EqualTo(1));
    }
    leases.Release(b);
    using (var parts = leases.TryRemoveVersion(version))
    {
      Assert.That(parts, Is.Not.Null);
      Assert.Throws<BlobNotFoundException>(() => leases.Take(b, [version], [1]));
    }
    using var second = leases.TryRemoveVolume(2);
    Assert.That(second, Is.Not.Null);
    leases.Take(b, [version], [1]);
    leases.Release(b);
    Assert.That(leases.Count, Is.Zero);
  }

  [Test]
  public async Task EnablingQuotaIncludesOutstandingGrowthAndRollbackReturnsBothLimits()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var counts = host.Store("files").Core.Counts;
    var pending = new BlobUsage(60, 1);
    counts.Reserve(pending);
    await host.Storage.SetContainerQuotaAsync("files", new() { MaximumBytes = 100, MaximumBlobs = 2 });
    await Assert.ThrowsAsync<BlobQuotaExceededException>(() => files.UploadAsync("too-large", new byte[41]));
    await files.UploadAsync("fits", new byte[40]);
    await Assert.ThrowsAsync<BlobQuotaExceededException>(() => files.UploadAsync("too-many", Array.Empty<byte>()));
    counts.Settle(pending, committed: false);
    await files.UploadAsync("last", new byte[60]);
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    await Assert.ThrowsAsync<BlobQuotaExceededException>(() => files.UploadAsync("more", new byte[1]));
    var stats = await files.GetStatisticsAsync();
    Assert.That((stats.Blobs, stats.Bytes), Is.EqualTo((2L, 100L)));
  }

  [Test]
  public async Task FailedMultiVolumeWriteRestoresAccountingAndQuota()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Quota = new() { MaximumBytes = 20, MaximumBlobs = 1 } });
    var core = host.Store("files").Core;
    var registry = core.Volumes;
    var first = registry.Open(8192).Number;
    var second = registry.Open(8192).Number;
    registry.Seal(second, 4096);
    Assert.That(registry.Retire(second), Is.Not.Null);
    var record = new BlobRecord
    {
      Kind = BlobKind.Extents, Size = 20, WriteId = Guid.NewGuid(),
      Extents = [new(first, 4096, 80, 10), new(second, 4096, 80, 10)]
    };
    var key = BlobKeys.OfBlob("bad");
    using (await core.Records.LockAsync(key))
      Assert.Throws<InvalidOperationException>(() => core.Apply(new BlobChanges().Put(key, record)));
    Assert.That(registry.LiveOf(first), Is.Zero);
    Assert.That(core.Find(key), Is.Null);
    await files.UploadAsync("good", new byte[20]);
    Assert.That((await files.GetStatisticsAsync()).Bytes, Is.EqualTo(20));
  }

  [Test]
  public async Task AccountingAndRetirementNeverBothWin()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    await host.Storage.CreateContainerAsync("files");
    var registry = host.Store("files").Core.Volumes;
    for (var i = 0; i < 64; i++)
    {
      var number = registry.Open(8192).Number;
      registry.Seal(number, 8192);
      BlobExtentLocation[] extents = [new(number, 4096, 80, 100), new(number, 4280, 80, 200)];
      var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      async Task<bool> AccountAsync()
      {
        await start.Task;
        try
        {
          registry.Account(extents);
          return true;
        }
        catch (InvalidOperationException) { return false; }
      }
      async Task<bool> RetireAsync()
      {
        await start.Task;
        return registry.Retire(number) != null;
      }
      var account = AccountAsync();
      var retire = RetireAsync();
      start.SetResult();
      var results = await Task.WhenAll(account, retire);
      Assert.That(results[0], Is.Not.EqualTo(results[1]));
      Assert.That(registry.LiveOf(number), Is.EqualTo(results[0] ? extents.Sum(e => e.StoredLength) : 0));
      if (results[0])
      {
        registry.Unaccount(extents);
        Assert.That(registry.Retire(number), Is.Not.Null);
      }
    }
  }

  [Test]
  public async Task DisconnectDuringCommitKeepsTheVolumeAndAppendTurnUntilTheCommitEnds()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new()
    {
      VolumeSize = BlobStorageOptions.MinimumVolumeSize,
      CompactionInterval = TimeSpan.FromHours(1)
    });
    var files = await host.Storage.CreateContainerAsync("files");
    var store = host.Store("files");
    await using var session = new BlobSession(ZoneTreeBlobUser.Create("writer", "test-secret-0123456789"), 1);
    var bytes = new byte[4 * 1024 * 1024];
    var append = await store.Appends.BeginAsync("log", null, 0, bytes.Length, default);
    session.Add(append);
    await append.AppendAsync(0, bytes, default);
    var first = store.Core.Volumes.Snapshot().Single().Record.Number;
    await files.UploadAsync("other", bytes);
    Assert.That(store.Core.Volumes.Snapshot().Length, Is.GreaterThan(1));

    Task<BlobProperties> commit;
    Task<BlobAppendWriter> next;
    using (await store.Core.Records.LockAsync(append.Key))
    {
      commit = append.CommitAsync(bytes.Length, WireBlobs.ChecksumText(XxHash3.HashToUInt64(bytes)), default);
      Assert.That(commit.IsCompleted, Is.False);
      await session.DisposeAsync();
      next = store.Appends.BeginAsync("log", null, bytes.Length, 0, default);
      Assert.That(next.IsCompleted, Is.False);
      Assert.That(store.Core.Volumes.Find(first).State, Is.EqualTo(BlobVolumeState.Open));
    }

    await commit.WaitAsync(TimeSpan.FromSeconds(10));
    using var following = await next.WaitAsync(TimeSpan.FromSeconds(10));
    Assert.That(following.Number, Is.EqualTo(2));
    Assert.That(store.Core.Volumes.Find(first).State, Is.EqualTo(BlobVolumeState.Sealed));
    Assert.That(store.Core.Volumes.LiveOf(first), Is.Positive);
  }

  [Test]
  public async Task ConcurrentWritersRotateVolumesAndPreserveAllPayloadsAcrossRestart()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new()
    {
      VolumeSize = BlobStorageOptions.MinimumVolumeSize,
      CompactionInterval = TimeSpan.FromHours(1)
    });
    var files = await host.Storage.CreateContainerAsync("files");
    var payloads = Enumerable.Range(0, 24).Select(i =>
    {
      var bytes = new byte[1024 * 1024 + i];
      new Random(i).NextBytes(bytes);
      return bytes;
    }).ToArray();
    await Task.WhenAll(payloads.Select((bytes, i) => files.UploadAsync($"key{i}", bytes)));
    var volumes = host.Store("files").Core.Volumes.Snapshot();
    Assert.That(volumes.Count(v => v.Record.State == BlobVolumeState.Sealed), Is.GreaterThanOrEqualTo(3));
    Assert.That(volumes.Count(v => v.Record.State == BlobVolumeState.Open), Is.EqualTo(1));
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    for (var i = 0; i < payloads.Length; i++)
    {
      await using var download = await files.DownloadAsync($"key{i}");
      var data = new byte[payloads[i].Length];
      await download.Content.ReadExactlyAsync(data);
      Assert.That(data.AsSpan().SequenceEqual(payloads[i]), Is.True);
    }
  }
}
