namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class DurabilityTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("wal-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [TestCase(SynchronousMode.Normal)]
  [TestCase(SynchronousMode.Full)]
  public async Task ClientsAndHostCanSyncCompletedWritesAcrossContainersWithoutCheckpointing(SynchronousMode mode)
  {
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = mode });
    var inline = "inline"u8.ToArray();
    var volume = new byte[65537];
    new Random(42).NextBytes(volume);
    await using (var user = await host.ConnectAsAsync("alice", "alice-secret-0123456789"))
    {
      IBlobStorage storage = user;
      var first = await storage.CreateContainerAsync("first");
      var second = await host.Storage.CreateContainerAsync("second");
      await Task.WhenAll(first.UploadAsync("one", inline), second.UploadAsync("two", volume));
      await storage.SyncWalAsync();
      await first.RenameAsync("one", "renamed");
      await host.Server.SyncWalAsync();
      await Task.WhenAll(storage.SyncWalAsync(), host.Server.SyncWalAsync());
      var status = await host.Server.Maintenance.GetStatusAsync();
      Assert.That(status.InMemoryRecordCount, Is.Positive);
      Assert.That(status.DiskSegmentRecordCount, Is.Zero);
    }

    await host.RestartAsync();
    await VerifyAsync("first", "renamed", inline);
    await VerifyAsync("second", "two", volume);

    async Task VerifyAsync(string container, string name, byte[] expected)
    {
      var files = await host.Storage.GetContainerAsync(container);
      await using var opened = await files.DownloadAsync(name);
      using var result = new MemoryStream();
      await opened.Content.CopyToAsync(result);
      Assert.That(result.ToArray(), Is.EqualTo(expected));
    }
  }

  [Test]
  public async Task CancelledSyncCanBeRetriedAndClosedHostRejectsSync()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var server = host.Server;
    var cancelled = new CancellationToken(true);
    await Assert.CatchAsync<OperationCanceledException>(() => host.Storage.SyncWalAsync(cancelled));
    await Assert.CatchAsync<OperationCanceledException>(() => server.SyncWalAsync(cancelled));
    await host.Storage.SyncWalAsync();
    await server.SyncWalAsync();
    await host.RestartAsync();
    await Assert.ThrowsAsync<ObjectDisposedException>(() => server.SyncWalAsync());
  }

  [Test]
  public void UndefinedModeIsInvalid() =>
      Assert.Throws<ArgumentOutOfRangeException>(() => new BlobStorageOptions { Synchronous = (SynchronousMode)99 }.Validate());
}
