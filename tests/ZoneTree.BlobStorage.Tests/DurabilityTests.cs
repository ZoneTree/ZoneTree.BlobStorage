namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class DurabilityTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("wal-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task WritesDuringAFlushShareTheNextFlushAndItsFailure()
  {
    var timeout = TimeSpan.FromSeconds(10);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var calls = 0;
    var flusher = new FlushCoalescer(() =>
    {
      switch (Interlocked.Increment(ref calls))
      {
        case 1:
          started.SetResult();
          if (!release.Wait(timeout))
            throw new TimeoutException();
          break;
        case 2:
          throw new IOException("Flush failed");
      }
    });

    var first = flusher.FlushAsync(1024);
    await started.Task.WaitAsync(timeout);
    var second = flusher.FlushAsync(1024);
    var third = flusher.FlushAsync(1024 * 1024);
    release.Set();

    await first.WaitAsync(timeout);
    Assert.That(second, Is.SameAs(third));
    await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(timeout));
    await flusher.FlushAsync(1024).WaitAsync(timeout);
    Assert.That(calls, Is.EqualTo(3));
  }

  [Test]
  public async Task ConcurrentWritersOnlyCompleteAfterAFlushCoversTheirWrite()
  {
    var written = 0;
    var durable = 0;
    var flusher = new FlushCoalescer(() => Volatile.Write(ref durable, Volatile.Read(ref written)));
    var writers = Enumerable.Range(1, 16).Select(async writer =>
    {
      for (var i = 0; i < 100; ++i)
      {
        var write = Interlocked.Increment(ref written);
        await flusher.FlushAsync(writer * 1024);
        Assert.That(Volatile.Read(ref durable), Is.GreaterThanOrEqualTo(write));
      }
    });
    await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(10));
  }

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
