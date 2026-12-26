using ZoneTree.Options;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class MetadataMaintenanceTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("metadata-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task ServerUsesSqlDefaultsWithOneOrderedJournalAndRawKeyLocks()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var metadata = host.Database.Metadata;
    var options = metadata.Tree.Maintenance.CloneOptions();
    Assert.That(metadata.Tree.Logger, Is.SameAs(host.Database.Logger));
    Assert.That(options.LockStripeCount, Is.EqualTo(1024));
    Assert.That(options.MutableSegmentMaxItemCount, Is.EqualTo(1_000_000));
    Assert.That(options.DiskSegmentMaxItemCount, Is.EqualTo(20_000_000));
    Assert.That(host.Database.Options.Synchronous, Is.EqualTo(SynchronousMode.Normal));
    Assert.That(options.WriteAheadLogOptions.EnableSyncJob, Is.True);
    Assert.That(options.WriteAheadLogOptions.SyncJobInterval, Is.EqualTo(TimeSpan.FromMilliseconds(500)));
    Assert.That(options.WriteAheadLogOptions.Mode, Is.EqualTo(WriteAheadLogMode.Shared));
    Assert.That(options.WriteAheadLogOptions.CompressionMethod, Is.EqualTo(CompressionMethod.None));
    Assert.That(options.DiskSegmentOptions.CompressionMethod, Is.EqualTo(CompressionMethod.Zstd));
    Assert.That(options.DiskSegmentOptions.DefaultSparseArrayStepSize, Is.EqualTo(64));
    var maintainer = metadata.Maintainer;
    Assert.That(maintainer.EnablePeriodicCompaction, Is.True);
    Assert.That(maintainer.PeriodicCompactionInterval, Is.EqualTo(TimeSpan.FromHours(1)));
    Assert.That(maintainer.EnableInactiveCacheCleanup, Is.True);
    Assert.That(maintainer.InactiveBlockCacheCleanupInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
  }

  [Test]
  public async Task PartialSegmentReachesDiskOnItsOwnTimerAndSurvivesRestart()
  {
    var storage = new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromDays(1),
      MutableSegmentMaxItemCount = 5000,
      DiskSegmentMaxItemCount = 50000,
      DiskSegmentOptions = { KeyCacheSize = 17, DefaultSparseArrayStepSize = 128 },
      WriteAheadLogOptions = { CompressionMethod = CompressionMethod.Zstd, MaximumChunkSize = 8L << 20 },
      MaintainerOptions =
      {
        MergeThreshold = 5000, MaximumReadOnlySegmentCount = 12,
        MinimumBottomSegmentsToMerge = 3, BottomSegmentsSizeRatio = 3.5,
        PeriodicCompactionInterval = TimeSpan.FromMilliseconds(100), EnableInactiveCacheCleanup = false,
        BlockCacheLifetime = TimeSpan.FromSeconds(2), InactiveBlockCacheCleanupInterval = TimeSpan.FromSeconds(7)
      }
    };
    await using var host = await TestServer.StartAsync(root.FullName, storage);
    var files = await host.Storage.CreateContainerAsync("files");
    var data = "survives"u8.ToArray();
    await files.UploadAsync("one", data);
    var metadata = host.Database.Metadata;
    var maintainer = metadata.Maintainer;
    Assert.That(maintainer.EnableInactiveCacheCleanup, Is.False);
    Assert.That(maintainer.InactiveBlockCacheCleanupInterval, Is.EqualTo(TimeSpan.FromSeconds(7)));
    Assert.That(maintainer.BlockCacheLifetime, Is.EqualTo(TimeSpan.FromSeconds(2)));
    Assert.That(maintainer.MaximumReadOnlySegmentCount, Is.EqualTo(12));
    Assert.That(maintainer.MinimumBottomSegmentsToMerge, Is.EqualTo(3));
    Assert.That(maintainer.BottomSegmentsSizeRatio, Is.EqualTo(3.5));
    storage.DiskSegmentOptions.KeyCacheSize = 400;
    storage.MaintainerOptions.MergeThreshold = 0;
    var options = metadata.Tree.Maintenance.CloneOptions();
    Assert.That(options.DiskSegmentOptions.KeyCacheSize, Is.EqualTo(17));
    Assert.That(maintainer.MergeThreshold, Is.EqualTo(5000));
    Assert.That(options.WriteAheadLogOptions.CompressionMethod, Is.EqualTo(CompressionMethod.Zstd));
    Assert.That(options.WriteAheadLogOptions.SharedModeOptions.MaximumChunkSize, Is.EqualTo(8L << 20));
    Assert.That(options.MutableSegmentMaxItemCount, Is.EqualTo(5000));
    Assert.That(options.DiskSegmentMaxItemCount, Is.EqualTo(50000));
    await TestServer.WaitUntilAsync(async () =>
    {
      var status = await host.Server.Maintenance.GetStatusAsync();
      return status.InMemoryRecordCount == 0 && status.DiskSegmentRecordCount >= 3;
    });
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    await using var download = await files.DownloadAsync("one");
    var result = new byte[data.Length];
    await download.Content.ReadExactlyAsync(result);
    Assert.That(result, Is.EqualTo(data));
  }

  [Test]
  public async Task AdministratorAndHostCanCoordinateCheckpointsWhileClientsWrite()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new()
    {
      MaintainerOptions = { EnablePeriodicCompaction = false }
    });
    var files = await host.Storage.CreateContainerAsync("files");
    var local = host.Server.Maintenance;
    var remote = host.Storage.Maintenance;
    Assert.That(host.Database.Metadata.Maintainer.EnablePeriodicCompaction, Is.False);
    Assert.That((await remote.GetStatusAsync()).InMemoryRecordCount, Is.Positive);
    await remote.EvictToDiskAsync();
    await local.WaitForBackgroundThreadsAsync();
    await Task.WhenAll(Enumerable.Range(0, 64).Select(i => files.UploadAsync($"n{i}", new byte[100]))
        .Cast<Task>().Append(remote.CheckpointAsync()));
    await local.CheckpointAsync();
    var status = await remote.GetStatusAsync();
    Assert.That(status.IsMerging, Is.False);
    Assert.That(status.ReadOnlySegmentCount, Is.Zero);
    Assert.That(status.DiskSegmentRecordCount, Is.GreaterThanOrEqualTo(66));
    Assert.That(status.BottomSegmentRecordCounts, Is.Empty);
    await remote.StartMergeAsync();
    await remote.WaitForBackgroundThreadsAsync();
    await remote.TryCancelBackgroundThreadsAsync();
    await remote.MergeAllBottomSegmentsAsync();
    await remote.CompactAsync();
    Assert.Throws<ArgumentOutOfRangeException>(() => remote.StartBottomSegmentsMergeAsync(3, 3));
    await host.RestartAsync();
    Assert.Throws<ObjectDisposedException>(() => local.GetStatusAsync());
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(64));
  }

  [Test]
  public async Task RequestedRangeAndFullCompactionMergeRealBottomSegments()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new()
    {
      DiskSegmentMaxItemCount = 10000,
      MaintainerOptions = { EnablePeriodicCompaction = false, MinimumBottomSegmentsToMerge = 0 }
    });
    host.DropsTotals = true;
    var files = await host.Storage.CreateContainerAsync("files");
    var core = host.Store("files").Core;
    await files.UploadAsync("sample", "content"u8.ToArray());
    var record = core.Find(BlobKeys.OfBlob("sample")).Encode();
    for (var batch = 0; batch < 3; batch++)
    {
      // Populate the metadata tree directly to make segments without 30,003 network round trips.
      for (var i = 0; i <= 10000; i++)
        core.Records.Upsert(BlobKeys.OfBlob($"b{batch}-{i}"), record);
      await host.Server.Maintenance.CheckpointAsync();
    }
    var remote = host.Storage.Maintenance;
    Assert.That((await remote.GetStatusAsync()).BottomSegmentRecordCounts.Count, Is.EqualTo(3));
    await remote.StartBottomSegmentsMergeAsync(0, 1);
    await remote.WaitForBackgroundThreadsAsync();
    Assert.That((await remote.GetStatusAsync()).BottomSegmentRecordCounts.Count, Is.EqualTo(2));
    await remote.CompactAsync();
    Assert.That((await remote.GetStatusAsync()).BottomSegmentRecordCounts.Count, Is.EqualTo(1));
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(30004));
  }

  [Test]
  public async Task NonAdministratorCannotInspectOrChangeTheSharedTree()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    await using var user = await host.ConnectAsAsync("alice", "alice-secret-0123456789");
    await user.CreateContainerAsync("mine");
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.Maintenance.GetStatusAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.Maintenance.CheckpointAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.Maintenance.CompactAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.Maintenance.CompactMetadataAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.Maintenance.CompactVolumesAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.Maintenance.TryCancelBackgroundThreadsAsync());
    Assert.That((await host.Server.Maintenance.GetStatusAsync()).DiskSegmentRecordCount, Is.Zero);
  }

  [Test]
  public async Task InvalidTimerIsRejectedBeforeCreatingStorage()
  {
    var path = Path.Combine(root.FullName, "rejected");
    var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
        ZoneTreeBlobServer.InitializeAsync(path, ZoneTreeBlobUser.Create("owner", "test-password", true),
            new BlobStorageOptions { MaintainerOptions = { InactiveBlockCacheCleanupInterval = TimeSpan.Zero } }));
    Assert.That(error.Message, Does.Contain("InactiveBlockCacheCleanupInterval"));
    Assert.That(Directory.Exists(path), Is.False);
  }
}
