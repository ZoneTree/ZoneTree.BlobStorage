using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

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

  [Test]
  public async Task AFailureAfterAnOverwriteIsCommittedDoesNotReportItsBlobAsNotStored(
      [Values(10, 300_000, 5_000_000)] int size, [Values] bool storageErrorIsAnArgumentException)
  {
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full });
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    await files.UploadAsync("a", Bytes(size, 1));
    var store = host.Store("files");
    var key = BlobKeys.OfBlob("a");
    // An overwrite that keeps the version before writes an intent, which commits it, and then its records.
    await FailingTree.RunAsync(store, async () => await Assert.ThrowsAsync<IOException>(() => files.UploadManyAsync([new("a", Bytes(size, 2))])),
        before: written =>
        {
          if (written.AsSpan().SequenceEqual(key))
            throw storageErrorIsAnArgumentException ? new ArgumentException("Injected") : new IOException("Injected");
        });
    Assert.That(store.Core.HasUnfinishedChange, Is.True);
    // The container takes no more writes until it recovers, which says nothing about the blobs either.
    await Assert.ThrowsAsync<InvalidOperationException>(() => files.UploadManyAsync([new("b", Bytes(10, 3))]));
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await ReadAsync(files, "a")).AsSpan().SequenceEqual(Bytes(size, 2)), Is.True);
  }

  /// <summary>A logger that fails on every error and warning.</summary>
  sealed class FailingLogger : IZoneTreeLogger
  {
    readonly ConsoleLogger console = new();
    internal readonly ConcurrentQueue<string> Failed = [];
    public ZoneTreeLogLevel Level { get => console.Level; set => console.Level = value; }
    public bool IsEnabled(ZoneTreeLogLevel level) => console.IsEnabled(level);

    public void Log(ZoneTreeLogLevel level, string message, Exception exception = null)
    {
      if (level is ZoneTreeLogLevel.Error or ZoneTreeLogLevel.Warning)
      {
        Failed.Enqueue(message);
        throw new IOException("Injected log failure");
      }
      console.Log(level, message, exception);
    }
  }

  [Test]
  public async Task AnIntentWhoseWriteFailedIsNotReplayedOverALaterWrite([Values] bool readAndLogFail)
  {
    var logger = new FailingLogger();
    await using var host = await TestServer.StartAsync(root.FullName, new() { Synchronous = SynchronousMode.Full }, logger: logger);
    var failed = false;
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    await files.UploadAsync("a", Bytes(10, 1));
    var store = host.Store("files");
    // The tree takes the intent before its write fails, so the store that opens next finds it.
    IOException error = null;
    await FailingTree.RunAsync(store, async () => error = await Assert.ThrowsAsync<IOException>(() => files.UploadAsync("a", Bytes(20, 2))),
        after: written =>
        {
          if (!BlobKeys.EveryIntent.Contains(written))
            return;
          failed = true;
          throw new IOException("Injected");
        },
        beforeRead: () =>
        {
          if (failed && readAndLogFail)
            throw new IOException("Injected read failure");
        });
    Assert.That(logger.Failed.Count(message => message.Contains("cannot be read after a write")), Is.EqualTo(readAndLogFail ? 1 : 0));
    // The client learns of the storage's failure, not of the logger's.
    Assert.That(logger.Failed.Count(message => message.StartsWith("Failed blob operation")), Is.EqualTo(1));
    Assert.That(error.Message, Is.EqualTo("Storage operation failed."));
    Assert.That(store.Core.HasUnfinishedChange, Is.True);
    await Assert.ThrowsAsync<InvalidOperationException>(() => files.UploadAsync("a", Bytes(30, 3)));
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That(await ReadAsync(files, "a"), Is.EqualTo(Bytes(20, 2)));
    Assert.That(await files.UploadManyAsync([new("a", Bytes(30, 3))]), Has.Count.EqualTo(1));
  }

  /// <summary>The bytes written to a container's volumes, those no record points at included.</summary>
  static long WrittenBytes(TestServer host, BlobContainerStore store)
      => store.Core.Volumes.Snapshot().Sum(volume => host.Database.Volumes.Find(store.Id, volume.Record.Number)?.Length ?? 0);

  /// <summary>Gives zeros, and runs an action once it gave the first half of them.</summary>
  sealed class InterruptedStream(int length, Func<Task> halfway) : MemoryStream(new byte[length])
  {
    bool interrupted;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      if (Position < Length / 2)
        return Read(buffer.Span[..(int)Math.Min(buffer.Length, Length / 2 - Position)]);
      if (!interrupted)
      {
        interrupted = true;
        await halfway();
      }
      return Read(buffer.Span);
    }
  }

  [Test]
  public async Task AWriteUnderWayStoresNoMoreBytesOnceItsContainerTakesNoChanges([Values] bool append)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var core = host.Store("files").Core;
    var bytes = 0L;
    using var content = new InterruptedStream(48 * 1024 * 1024, async () =>
    {
      // The pieces sent before go to their end first.
      for (var before = -1L; before != (bytes = WrittenBytes(host, host.Store("files"))); await Task.Delay(300))
        before = bytes;
      await FailingTree.RunAsync(host.Store("files"), async () => await Assert.ThrowsAsync<IOException>(() => files.UploadAsync("small", Bytes(10, 1))),
          after: _ => throw new IOException("Injected"));
      Assert.That(core.HasUnfinishedChange, Is.True);
    });
    if (append)
      await Assert.ThrowsAsync<InvalidOperationException>(() => files.AppendAsync("log", content));
    else
    {
      var upload = await files.BeginUploadAsync("parts");
      await Assert.ThrowsAsync<InvalidOperationException>(() => upload.UploadPartAsync(1, content));
    }
    Assert.That(bytes, Is.GreaterThan(8 * 1024 * 1024));
    Assert.That(WrittenBytes(host, host.Store("files")), Is.EqualTo(bytes));

    // Copies and compaction write extents one by one through the same writer.
    using var holds = new BlobVolumeHolds();
    var header = BlobExtentFormat.CreateHeader(BlobKeys.OfBlob("copy"), Guid.NewGuid(), 0, Bytes(10, 1));
    await Assert.ThrowsAsync<InvalidOperationException>(() => core.Writer.AppendAsync(header, Bytes(10, 1), holds, default));
  }

  /// <summary>Content that counts how often it is read.</summary>
  sealed class CountedContent(int length) : MemoryManager<byte>
  {
    readonly byte[] bytes = new byte[length];
    internal int Reads;

    public override Span<byte> GetSpan()
    {
      Interlocked.Increment(ref Reads);
      return bytes;
    }

    public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
    public override void Unpin() { }
    protected override void Dispose(bool disposing) { }
  }

  [Test]
  public async Task AnUploadThatWaitedWhileItsContainerStoppedTakingChangesSendsNoContent()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var upload = await files.BeginUploadAsync("parts");
    var store = host.Store("files");
    var users = (BlobUsers)typeof(ZoneTreeBlobServer).GetField("users", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host.Server);
    var references = typeof(BlobContainerStore).GetField("references", BindingFlags.Instance | BindingFlags.NonPublic);
    var slots = users.Connections.Values.Single().BodySlots;
    var count = slots.CurrentCount;
    for (var i = 0; i < count; ++i)
      await slots.WaitAsync();
    var idle = (int)references.GetValue(store);
    var content = new CountedContent(1024 * 1024);
    var part = upload.UploadPartAsync(1, content.Memory);
    await TestServer.WaitUntilAsync(() => (int)references.GetValue(store) > idle);
    // The request holds the store, and is at the slots shortly after.
    await Task.Delay(200);
    await FailingTree.RunAsync(store, async () => await Assert.ThrowsAsync<IOException>(() => files.UploadAsync("small", Bytes(10, 1))),
        after: _ => throw new IOException("Injected"));
    Assert.That(store.HasUnfinishedChange, Is.True);
    Assert.That(part.IsCompleted, Is.False);
    var reads = content.Reads;
    slots.Release(count);
    await Assert.ThrowsAsync<InvalidOperationException>(() => part);
    Assert.That(content.Reads, Is.EqualTo(reads));
    Assert.That(slots.CurrentCount, Is.EqualTo(count));
  }

  /// <summary>A write of 20 records that fails at one of them, before the tree takes it or after.</summary>
  [TestCase(1, false, 0)]
  [TestCase(1, true, 1)]
  [TestCase(11, false, 10)]
  [TestCase(11, true, 11)]
  public async Task AFailedWriteOfManyRecordsRecoversWhatItStored(int failsAt, bool afterTheTreeTookIt, int stored)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await host.Storage.SetContainerQuotaAsync("files", new BlobContainerQuota { MaximumBlobs = 20 });
    var blobs = Enumerable.Range(0, 20).Select(i => new BlobUploadContent($"{i}", Bytes(i % 2 == 0 ? 10 : 10_000, i))).ToArray();
    var upload = await files.BeginUploadAsync("parts");
    var written = 0;
    void Fail(byte[] key)
    {
      if (BlobKeys.KindOf(key) == BlobKeys.Blob && ++written == failsAt)
        throw new IOException("Injected");
    }
    await FailingTree.RunAsync(host.Store("files"), async () => await Assert.ThrowsAsync<IOException>(() => files.UploadManyAsync(blobs)),
        before: afterTheTreeTookIt ? null : Fail, after: afterTheTreeTookIt ? Fail : null);

    // The container goes on if nothing was stored, and else takes no change until a restart. Its blobs stay readable.
    Assert.That(host.Store("files").HasUnfinishedChange, Is.EqualTo(stored != 0));
    await VerifyAsync(counted: stored == 0);
    if (stored != 0)
    {
      var bytes = WrittenBytes(host, host.Store("files"));
      await Assert.ThrowsAsync<InvalidOperationException>(() => files.UploadManyAsync(blobs));
      await Assert.ThrowsAsync<InvalidOperationException>(() => files.UploadAsync("20", Bytes(10_000, 1)));
      await Assert.ThrowsAsync<InvalidOperationException>(() => upload.UploadPartAsync(1, Bytes(10_000, 1)));
      await Assert.ThrowsAsync<InvalidOperationException>(() => upload.UploadPartAsync(1, Bytes(5_000_000, 1)));
      Assert.That(WrittenBytes(host, host.Store("files")), Is.EqualTo(bytes), "A write that is refused stores no bytes.");
      await host.RestartAsync();
      files = await host.Storage.GetContainerAsync("files");
      await VerifyAsync(counted: true);
    }
    // The room reserved for the others is free again.
    Assert.That(await files.UploadManyAsync(blobs), Has.Count.EqualTo(20));

    async Task VerifyAsync(bool counted)
    {
      var core = host.Store("files").Core;
      var listed = new List<BlobItem>();
      await foreach (var item in files.EnumerateAsync())
        listed.Add(item);
      Assert.That(listed, Has.Count.EqualTo(stored));
      foreach (var item in listed)
        Assert.That(await ReadAsync(files, item.Name), Is.EqualTo(blobs[int.Parse(item.Name)].Content.ToArray()));
      if (!counted)
        return;
      var statistics = await files.GetStatisticsAsync();
      Assert.That((statistics.Blobs, statistics.Bytes), Is.EqualTo(((long)stored, listed.Sum(item => item.Size))));
      var extents = listed.Select(item => core.Find(BlobKeys.OfBlob(item.Name)).Extents ?? []).Sum(all => all.Sum(extent => (long)extent.StoredLength));
      Assert.That(core.Volumes.Snapshot().Sum(volume => volume.Live), Is.EqualTo(extents));
    }
  }

  public enum Overwrite { Single, Batch, Parts, Version }

  /// <summary>
  /// A write that fails can leave the records as they were, whether its outcome cannot be read or a read finds what the
  /// journal never got. The bytes of the blob it replaces must stay.
  /// </summary>
  [Test]
  public async Task AnOverwriteOfUnknownOutcomeKeepsTheBytesOfTheBlobBefore([Values] Overwrite kind, [Values] bool readFails)
  {
    await using var host = await TestServer.StartAsync(root.FullName, new()
    {
      CompactionInterval = TimeSpan.FromHours(1), DownloadLease = TestServer.TestLease
    });
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = kind == Overwrite.Version });
    BlobUploadContent[] Blobs(int size, int seed)
        => [.. Enumerable.Range(0, kind == Overwrite.Batch ? 5 : 1).Select(i => new BlobUploadContent($"{i}", Bytes(size, seed + i)))];
    var before = Blobs(10_000, 1);
    var after = Blobs(kind == Overwrite.Parts ? 5_000_000 : 10_000, 100);
    await files.UploadManyAsync(before);
    // A restart seals the volume, so maintenance can take it once nothing uses it.
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    var store = host.Store("files");
    var intent = kind is Overwrite.Parts or Overwrite.Version;
    bool Fails(byte[] key) => intent ? BlobKeys.EveryIntent.Contains(key) : BlobKeys.KindOf(key) == BlobKeys.Blob;
    var failed = false;
    await FailingTree.RunAsync(store, async () => await Assert.ThrowsAsync<IOException>(() => files.UploadManyAsync(after)),
        before: key =>
        {
          if (!readFails || !Fails(key))
            return;
          failed = true;
          throw new IOException("Injected");
        },
        beforeRead: () =>
        {
          if (failed)
            throw new IOException("Injected");
        },
        loses: key => !readFails && Fails(key));

    Assert.That(store.HasUnfinishedChange, Is.True);
    await Task.Delay(host.Lease * 1.5);
    await host.RunRoundsAsync();
    await host.RunRoundsAsync();
    Assert.That(store.Core.Volumes.Snapshot().Select(volume => volume.Record.State), Has.None.EqualTo(BlobVolumeState.Retired));
    await VerifyAsync();
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    await VerifyAsync();
    await files.UploadManyAsync(after);

    async Task VerifyAsync()
    {
      foreach (var blob in before)
        Assert.That((await ReadAsync(files, blob.Name)).AsSpan().SequenceEqual(blob.Content.Span), Is.True);
    }
  }

  [Test]
  public void AnOutcomeWithAnErrorThatRefusesNothingFailsTheUpload()
  {
    static WireUploadOutcome With(string code) => new(null, code, "message");
    foreach (var error in new Exception[] { new BlobQuotaExceededException(), new BlobConditionFailedException(), new BlobCorruptionException(), new ArgumentException() })
      Assert.That(WireUploadOutcome.Refused(error).ReadRefusal(), Is.InstanceOf(error.GetType()));
    Assert.Throws<IOException>(() => With(PureGate.Socket.Protocol.SocketProtocolError.HandlerFailed).ReadRefusal());
    Assert.Throws<IOException>(() => With("unknown").ReadRefusal());
    Assert.Throws<InvalidOperationException>(() => With("invalid").ReadRefusal());
    Assert.Throws<BlobContainerNotFoundException>(() => With("container_missing").ReadRefusal());
  }

  [Test]
  public async Task ANameGivenManyTimesTakesAFewLockAttemptsForEach()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(10, 1);
    var checksum = WireBlobs.ChecksumText(System.IO.Hashing.XxHash3.HashToUInt64(content));
    var store = host.Store("files");
    var tree = await FailingTree.RunAsync(store, async () =>
    {
      var outcomes = await store.Writes.PutManyAsync(Enumerable.Repeat(new WireUploadEntry("same", null, checksum, content), 4000).ToArray(), default);
      Assert.That(outcomes.All(outcome => outcome.ErrorCode == null), Is.True);
    });
    Assert.That((await files.GetStatisticsAsync()).Uploads, Is.EqualTo(4000));
    Assert.That(tree.LocksTried, Is.LessThan(20 * 4000));
  }

  [Test]
  public void AReplyWithATimeOutOfRangeIsMalformedAndRefusesNothing()
  {
    using var output = WireOutput.Take();
    var writer = new FormatWriter(output);
    for (var i = 0; i < 3; ++i)
      writer.WriteString(null);
    writer.WriteLong(10);
    for (var i = 0; i < 3; ++i)
      writer.WriteString("x");
    writer.WriteLong(long.MaxValue);
    writer.WriteLong(0);
    writer.WriteStringMap(null);
    writer.WriteBool(false);
    Assert.Throws<InvalidDataException>(() => WireBlobCalls.Put.ReadReply(output.Written));
  }

  [Test]
  public async Task LargeBlobsNeedOneUploadOfTheirConnectionAtATime()
  {
    await using var host = await TestServer.StartAsync(root.FullName, maxUploads: 1);
    var files = await host.Storage.CreateContainerAsync("files");
    var blobs = Enumerable.Range(0, 5).Select(i => new BlobUploadContent($"large{i}", Bytes(5_000_000, i)))
        .Append(new BlobUploadContent("small", Bytes(10, 9))).ToArray();
    var stored = await files.UploadManyAsync(blobs);
    Assert.That(stored.Select(properties => properties.Name), Is.EqualTo(blobs.Select(blob => blob.Name)));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(6));
    Assert.That(await ReadAsync(files, "large4"), Is.EqualTo(blobs[4].Content.ToArray()));
  }

  [Test]
  public async Task ABrokenConditionRefusesItsBlobAlone()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var first = await files.UploadAsync("matched", Bytes(10, 1));
    BlobUploadOptions When(string ifMatch, string ifNoneMatch) => new() { Conditions = new BlobConditions(ifMatch, ifNoneMatch) };
    var error = await Assert.ThrowsAsync<BlobUploadManyException>(() => files.UploadManyAsync(
    [
      new("a", Bytes(10, 2)), new("b", Bytes(10, 2), When("\ud800", null)), new("c", Bytes(10, 2), When(null, "x\udc00")),
      new("d", Bytes(10, 2), When(null, new string('x', BlobNames.MaximumConditionLength + 1))),
      new("matched", Bytes(10, 2), When(first.VersionTag, null)), new("e", Bytes(10, 2))
    ]));
    Assert.That(error.Results.Select(result => result.Error?.GetType()), Is.EqualTo(new[]
        { null, typeof(ArgumentException), typeof(ArgumentException), typeof(ArgumentException), null, null }));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(3));
  }

  [Test]
  public async Task ANameGivenTwiceIsWrittenTwice()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    var stored = await files.UploadManyAsync(Enumerable.Range(0, 200).Select(i => new BlobUploadContent($"{i % 50}", Bytes(10, i))));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Versions, statistics.Uploads), Is.EqualTo((50L, 150L, 200L)));
    Assert.That(stored.Select(properties => properties.VersionTag), Is.Unique);
  }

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

    // The largest blob a batch takes, with the longest name and options, and a blob a byte larger.
    var options = new BlobUploadOptions
    {
      ContentType = new string('\u4e00', BlobNames.MaximumContentTypeLength),
      Metadata = Enumerable.Range(0x4e00, BlobNames.MaximumMetadataLength).ToDictionary(i => $"{(char)i}", _ => ""),
      Conditions = new(new string('\u4e00', BlobNames.MaximumConditionLength), new string('\u4e00', BlobNames.MaximumConditionLength))
    };
    BlobNames.ValidateUpload(options);
    using var largest = WireOutput.Take();
    new WireUploadEntry(new string('\u4e00', BlobNames.MaximumBlobLength), options, "0000000000000000", new byte[WireBlobs.MaximumBatchedBytes])
        .Write(new FormatWriter(largest));
    Assert.That(largest.Written.Length, Is.LessThanOrEqualTo(WireBlobs.MaximumEntryBytes));
    Assert.That(WireUploadEntry.ReadAll(1, largest.Written), Has.Length.EqualTo(1));
    using var tooLarge = WireOutput.Take();
    new WireUploadEntry("name", null, null, new byte[WireBlobs.MaximumBatchedBytes + 1]).Write(new FormatWriter(tooLarge));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(1, tooLarge.Written));
    using var tooLong = WireOutput.Take();
    for (var i = 0; i < 17; ++i)
      new WireUploadEntry("name", null, null, new byte[WireBlobs.MaximumBatchedBytes]).Write(new FormatWriter(tooLong));
    Assert.Throws<InvalidDataException>(() => WireUploadEntry.ReadAll(17, tooLong.Written));
  }

  [Test]
  public void AReplyOfTooManyOutcomesIsMalformed()
  {
    static WireUploadOutcome[] RoundTrip(int count)
    {
      using var output = WireOutput.Take();
      WireUploadOutcome.Fields.Write(new FormatWriter(output), Enumerable.Repeat(new WireUploadOutcome(null, "quota", "Full."), count).ToArray());
      var reader = new FormatReader(output.Written);
      return WireUploadOutcome.Fields.Read(ref reader);
    }
    Assert.That(RoundTrip(WireBlobs.MaximumBatchNames), Has.Length.EqualTo(WireBlobs.MaximumBatchNames));
    Assert.Throws<InvalidDataException>(() => RoundTrip(WireBlobs.MaximumBatchNames + 1));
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
