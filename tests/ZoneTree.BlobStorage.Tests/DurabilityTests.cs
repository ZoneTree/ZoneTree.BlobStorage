using System.Reflection;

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

  [Test]
  public async Task FullWritesOfOneConnectionShareASyncWhichHoldsBackNoOtherRequest()
  {
    const int Writers = 16;
    var timeout = TimeSpan.FromSeconds(10);
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full });
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("before", "before"u8.ToArray());

    var metadata = host.Database.Metadata;
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var syncs = 0;
    metadata.Syncs = new FlushCoalescer(() =>
    {
      if (Interlocked.Increment(ref syncs) == 1)
      {
        started.SetResult();
        if (!release.Wait(timeout * 3))
          throw new TimeoutException();
      }
      metadata.Tree.SyncWalAsync().GetAwaiter().GetResult();
    });

    try
    {
      var first = files.UploadAsync("first", "first"u8.ToArray());
      await started.Task.WaitAsync(timeout);

      // The disk is still busy with the first write. The same connection stores and reads other blobs meanwhile.
      var others = Enumerable.Range(0, Writers).Select(i => files.UploadAsync($"other-{i}", new byte[] { (byte)i })).ToArray();
      var records = host.Store("files").Core.Records;
      await TestServer.WaitUntilAsync(() => Enumerable.Range(0, Writers).All(i => records.TryGet(BlobKeys.OfBlob($"other-{i}"), out _)));
      await using (var opened = await files.DownloadAsync("before").WaitAsync(timeout))
        Assert.That(opened.Properties.Size, Is.EqualTo(6));
      Assert.That(first.IsCompleted, Is.False);
      Assert.That(others.Any(other => other.IsCompleted), Is.False);

      release.Set();
      await Task.WhenAll([first, .. others]).WaitAsync(timeout);
      // One sync for the first write and one for the rest, with room for a few that asked just after the release.
      Assert.That(syncs, Is.InRange(2, Writers / 2));
    }
    finally { release.Set(); }
  }

  [Test]
  public async Task AFullWriteNeedsOnlyTheWalSyncWhichProtectsItsVolumeBytes()
  {
    var timeout = TimeSpan.FromSeconds(10);
    var payload = new byte[60001];
    new Random(42).NextBytes(payload);
    string path;
    long offset;
    await using (var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full }))
    {
      var files = await host.Storage.CreateContainerAsync("files");
      var volume = await OpenVolumeAsync(host, files, payload);
      path = volume.Path;
      using var release = new ManualResetEventSlim();
      SetFlusher(volume, new FlushCoalescer(() =>
      {
        release.Wait(timeout * 3);
        throw new IOException("Injected flush failure");
      }));

      // What each sync covers is what the tree held when it started.
      var records = host.Store("files").Core.Records;
      var metadata = host.Database.Metadata;
      var covered = new List<(bool Record, int Copies)>();
      metadata.Syncs = new FlushCoalescer(() =>
      {
        covered.Add((records.TryGet(BlobKeys.OfBlob("sample"), out _), CountCopies(records)));
        metadata.Tree.SyncWalAsync().GetAwaiter().GetResult();
      });
      try
      {
        // The volume is not flushed until the write is acknowledged, and never succeeds.
        await files.UploadAsync("sample", payload).WaitAsync(timeout);
        Assert.That(covered, Is.EqualTo(new[] { (true, 1) }));
      }
      finally { release.Set(); }
      offset = host.Store("files").Core.Find(BlobKeys.OfBlob("sample")).Extents.Single().Offset;
    }

    // Lose the volume bytes that no flush made durable.
    using (var file = File.OpenWrite(path))
      file.SetLength(offset);
    await using var recovered = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full });
    Assert.That(CountCopies(recovered.Store("files").Core.Records), Is.Zero);
    await using var opened = await (await recovered.Storage.GetContainerAsync("files")).DownloadAsync("sample");
    using var result = new MemoryStream();
    await opened.Content.CopyToAsync(result);
    Assert.That(result.ToArray(), Is.EqualTo(payload));
  }

  [Test]
  public async Task AFullBatchWaitsForTheVolumeFlushItsExtentsShare()
  {
    const int Blobs = 8;
    var timeout = TimeSpan.FromSeconds(10);
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full });
    var files = await host.Storage.CreateContainerAsync("files");
    var volume = await OpenVolumeAsync(host, files, new byte[60001]);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    SetFlusher(volume, new FlushCoalescer(() =>
    {
      started.TrySetResult();
      if (!release.Wait(timeout * 3))
        throw new TimeoutException();
    }));

    var records = host.Store("files").Core.Records;
    var upload = files.UploadManyAsync(Enumerable.Range(0, Blobs).Select(i => new BlobUploadContent($"batch-{i}", new byte[60001])));
    try
    {
      await started.Task.WaitAsync(timeout);
      Assert.That(CountCopies(records), Is.Zero);
      Assert.That(Enumerable.Range(0, Blobs).Any(i => records.TryGet(BlobKeys.OfBlob($"batch-{i}"), out _)), Is.False);
      Assert.That(upload.IsCompleted, Is.False);
    }
    finally { release.Set(); }
    await upload.WaitAsync(timeout);
    Assert.That(Enumerable.Range(0, Blobs).All(i => records.TryGet(BlobKeys.OfBlob($"batch-{i}"), out _)), Is.True);
  }

  [Test]
  public async Task FullWritesOverABlockGetNoCopyWhileManyBytesWaitForTheVolume()
  {
    var timeout = TimeSpan.FromSeconds(10);
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full });
    var files = await host.Storage.CreateContainerAsync("files");
    var volume = await OpenVolumeAsync(host, files, new byte[60001]);
    using var release = new ManualResetEventSlim();
    var flushes = 0;
    var flusher = new FlushCoalescer(() =>
    {
      // A slow flush first, after which medium writes can use a copy.
      if (Interlocked.Increment(ref flushes) == 1)
        Thread.Sleep(5);
      else if (!release.Wait(timeout * 3))
        throw new TimeoutException();
    });
    await flusher.FlushAsync(0);
    SetFlusher(volume, flusher);
    Task waiting;
    try
    {
      // Seven copies of 512 KiB fit in 4 MiB with their headers.
      for (var i = 0; i < 7; ++i)
        await files.UploadAsync($"medium-{i}", new byte[VolumeRecovery.MaxPayload]).WaitAsync(timeout);
      var copies = CountCopies(host.Store("files").Core.Records);
      waiting = files.UploadAsync("waiting", new byte[VolumeRecovery.MaxPayload]);
      await files.UploadAsync("small", new byte[60001]).WaitAsync(timeout);
      Assert.That(CountCopies(host.Store("files").Core.Records), Is.EqualTo(copies + 1));
      Assert.That(waiting.IsCompleted, Is.False);
    }
    finally { release.Set(); }
    await waiting.WaitAsync(timeout);
  }

  /// <summary>Stores a blob in a volume and returns the volume, once no recovery copy is left.</summary>
  static async Task<BlobVolume> OpenVolumeAsync(TestServer host, IBlobContainer files, byte[] payload)
  {
    await files.UploadAsync("first", payload);
    var store = host.Store("files");
    await TestServer.WaitUntilAsync(() => CountCopies(store.Core.Records) == 0);
    return host.Database.Volumes.Find(store.Id, store.Core.Find(BlobKeys.OfBlob("first")).Extents.Single().Volume);
  }

  static void SetFlusher(BlobVolume volume, FlushCoalescer flusher)
      => typeof(BlobVolume).GetField("Flusher", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(volume, flusher);

  static int CountCopies(BlobRecords records)
  {
    using var cursor = records.CreateIterator();
    cursor.Seek(BlobKeys.EveryRecovery.Lower);
    var count = 0;
    while (cursor.Next() && BlobKeys.EveryRecovery.Contains(cursor.CurrentKey))
      ++count;
    return count;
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

  [TestCase(60001, false, false)]
  [TestCase(60001, true, false)]
  [TestCase(VolumeRecovery.MaxPayload, false, false)]
  [TestCase(200003, true, false)]
  [TestCase(200003, false, true)]
  public async Task RecoveryRestoresAnUnflushedExtentAndSkipsADamagedCopy(int length, bool corrupt, bool partialCleanup)
  {
    var payload = new byte[length];
    new Random(42).NextBytes(payload);
    byte[] key;
    string path;
    long offset;
    await using (var host = await TestServer.StartAsync(root.FullName))
    {
      var files = await host.Storage.CreateContainerAsync("replay");
      await files.UploadAsync("sample", payload);
      var store = host.Store("replay");
      var location = store.Core.Find(BlobKeys.OfBlob("sample")).Extents.Single();
      var volume = host.Database.Volumes.Find(store.Id, location.Volume);
      path = volume.Path;
      offset = location.Offset;
      key = BlobKeys.OfRecovery(location.Volume, offset);
      var records = store.Core.Records;
      await TestServer.WaitUntilAsync(() => !records.TryGet(key, out _));

      var header = new byte[location.HeaderLength];
      using (var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        Assert.That(RandomAccess.Read(file, header, offset), Is.EqualTo(header.Length));
      var attempts = 0;
      var failed = new FlushCoalescer(() =>
      {
        if (Interlocked.Increment(ref attempts) > 1)
          throw new IOException("Injected flush failure");
        Thread.Sleep(5);
      });
      if (length > BlobExtentFormat.BlockSize)
        Assert.That(host.Database.Recovery.TryLog(volume, offset, header, payload, failed), Is.False);
      await failed.FlushAsync(length);
      Assert.That(failed.Slow, Is.True);
      var copy = payload.ToArray();
      if (corrupt)
        copy[^1] ^= 1;
      Assert.That(host.Database.Recovery.TryLog(volume, offset, header, copy, failed), Is.True);
      if (partialCleanup)
      {
        // The volume was made durable before the first block was removed.
        records.Delete(key);
        key = BlobKeys.OfRecovery(location.Volume, offset, 1);
      }
      await host.Storage.SyncWalAsync();
      Assert.That(records.TryGet(key, out _), Is.True);
    }

    // Model a lost volume tail with the metadata and recovery copy intact.
    if (!partialCleanup)
    {
      using var file = File.OpenWrite(path);
      file.SetLength(offset);
    }
    if (corrupt)
    {
      // The server opens without the lost bytes, and a read of them says so.
      await using var opened = await TestServer.StartAsync(root.FullName);
      Assert.That(opened.Store("replay").Core.Records.TryGet(key, out _), Is.False);
      var damaged = await opened.Storage.GetContainerAsync("replay");
      await Assert.ThrowsAsync<BlobCorruptionException>(async () =>
      {
        await using var download = await damaged.DownloadAsync("sample");
        await download.Content.CopyToAsync(Stream.Null);
      });
      return;
    }
    await using var recovered = await TestServer.StartAsync(root.FullName);
    for (var pass = 0; pass < 2; ++pass)
    {
      if (pass == 1)
        await recovered.RestartAsync();
      Assert.That(recovered.Store("replay").Core.Records.TryGet(key, out _), Is.False);
      var files = await recovered.Storage.GetContainerAsync("replay");
      await using var opened = await files.DownloadAsync("sample");
      using var result = new MemoryStream();
      await opened.Content.CopyToAsync(result);
      Assert.That(result.ToArray(), Is.EqualTo(payload));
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
