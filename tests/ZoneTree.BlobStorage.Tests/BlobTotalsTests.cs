using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>
/// The totals a clean shutdown saves. <see cref="TestServer"/> also compares them with the records at every stop, so
/// the tests of the other features check them for what those do.
/// </summary>
public sealed class BlobTotalsTests
{
  const int KiB = 1024;
  const int MiB = 1024 * KiB;
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("totals-");

  [TearDown]
  public void Delete() => root.Delete(true);

  sealed class Warnings : IZoneTreeLogger
  {
    readonly List<string> messages = [];
    internal int Unusable
    {
      get
      {
        lock (messages)
          return messages.Count(message => message.Contains("could not be used"));
      }
    }
    public ZoneTreeLogLevel Level { get; set; } = ZoneTreeLogLevel.Warning;
    public bool IsEnabled(ZoneTreeLogLevel level) => level != ZoneTreeLogLevel.None && level <= Level;
    public void Log(ZoneTreeLogLevel level, string message, Exception exception = null)
    {
      lock (messages)
        messages.Add(message);
    }
  }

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

  static BlobStorageOptions SmallVolumes() => new()
  {
    CompactionInterval = TimeSpan.FromHours(1),
    DownloadLease = TestServer.TestLease,
    VolumeSize = BlobStorageOptions.MinimumVolumeSize,
    CompactionThreshold = 0.05
  };

  Task<BlobMetadata> OpenMetadataAsync()
      => BlobMetadata.OpenAsync(root.FullName, requireExisting: true, SmallVolumes(), new Warnings());

  [Test]
  public async Task ACleanRestartStartsFromTheSavedTotalsAndCompactsByThem()
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions { Versioning = true });
    await host.Storage.CreateContainerAsync("empty");
    var kept = new Dictionary<string, byte[]>();
    for (var index = 0; index < 6; ++index)
    {
      kept[$"kept/{index}"] = Bytes(MiB, index);
      await files.UploadAsync($"kept/{index}", kept[$"kept/{index}"]);
      await files.UploadAsync($"gone/{index}", Bytes(MiB, 100 + index));
    }
    kept["inline"] = Bytes(100, 7);
    await files.UploadAsync("inline", Bytes(200, 8));
    await files.UploadAsync("inline", kept["inline"]);
    kept["log"] = Bytes(300 * KiB, 9);
    await files.AppendAsync("log", kept["log"]);
    var upload = await files.BeginUploadAsync("parts");
    var part = Bytes(200 * KiB, 10);
    await upload.UploadPartAsync(1, part);
    await files.StageAsync(Bytes(KiB, 11));
    var before = await files.GetStatisticsAsync();

    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
    Assert.That(host.Store("empty").CountedRecords, Is.False);
    files = await host.Storage.GetContainerAsync("files");
    var after = await files.GetStatisticsAsync();
    Assert.That((after.Blobs, after.Bytes, after.Versions, after.VersionBytes, after.UploadBytes),
        Is.EqualTo((before.Blobs, before.Bytes, before.Versions, before.VersionBytes, before.UploadBytes)));

    // Volumes that lose blobs now are compacted by the live bytes that were loaded.
    await host.Storage.SetContainerVersioningAsync("files", false);
    var stored = host.Store("files").Core.Volumes.StoredBytes();
    for (var index = 0; index < 6; ++index)
      await files.DeleteAsync($"gone/{index}");
    await host.RunRoundsAsync();
    await Task.Delay(TestServer.TestLease * 2);
    await host.RunRoundsAsync();
    Assert.That(host.Store("files").Core.Volumes.StoredBytes(), Is.LessThan(stored - 4 * MiB));
    upload = await files.ResumeUploadAsync(upload.Id);
    await upload.CompleteAsync();
    kept["parts"] = part;
    foreach (var (name, content) in kept)
      Assert.That(await ReadAsync(files, name), Is.EqualTo(content), name);

    // A second clean restart has the totals of what changed since the first.
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
    files = await host.Storage.GetContainerAsync("files");
    foreach (var (name, content) in kept)
      Assert.That(await ReadAsync(files, name), Is.EqualTo(content), name);
  }

  [Test]
  public async Task ARunningServerKeepsNoTotalsSoAStartAfterACrashCounts()
  {
    var log = new Warnings();
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: log);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(10 * KiB, 1));
    var key = BlobMetadata.TotalsKey(host.Store("files").Id);
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
    Assert.That(host.Database.Metadata.Tree.TryGet(key, out _), Is.False);

    files = await host.Storage.GetContainerAsync("files");
    await files.UploadAsync("b", Bytes(20 * KiB, 2));
    host.DropsTotals = true;
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.True);
    Assert.That(log.Unusable, Is.Zero);
    files = await host.Storage.GetContainerAsync("files");
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Bytes), Is.EqualTo((2L, 30L * KiB)));
  }

  public enum Damage { Flipped, Truncated, OtherFormat, MissingVolume }

  [Test]
  public async Task TotalsThatCannotBeUsedAreCountedAgain([Values] Damage damage)
  {
    var log = new Warnings();
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes(), logger: log);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(100 * KiB, 1);
    await files.UploadAsync("a", content);
    var id = host.Store("files").Id;
    await host.StopAsync();
    using (var metadata = await OpenMetadataAsync())
    {
      Assert.That(metadata.Tree.TryGet(BlobMetadata.TotalsKey(id), out var saved), Is.True);
      var bytes = saved.ToArray();
      switch (damage)
      {
        case Damage.Flipped:
          bytes[^1] ^= 1;
          break;
        case Damage.Truncated:
          bytes = bytes[..^3];
          break;
        case Damage.OtherFormat:
          bytes = Checked([2, 1, 2, 3]);
          break;
        case Damage.MissingVolume:
          var totals = BlobTotals.Decode(bytes);
          bytes = (totals with { Volumes = [.. totals.Volumes, new(99, 10, 5000)] }).Encode();
          break;
      }
      metadata.Tree.Upsert(BlobMetadata.TotalsKey(id), bytes);
      await metadata.SyncAsync();
    }
    await host.StartAgainAsync();
    Assert.That(host.Store("files").CountedRecords, Is.True);
    Assert.That(log.Unusable, Is.EqualTo(1));
    files = await host.Storage.GetContainerAsync("files");
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Bytes), Is.EqualTo((1L, (long)content.Length)));
    Assert.That(await ReadAsync(files, "a"), Is.EqualTo(content));

    static byte[] Checked(byte[] payload)
    {
      var output = new System.Buffers.ArrayBufferWriter<byte>();
      CheckedRecords.Write(output, payload, static (writer, bytes) =>
      {
        foreach (var value in bytes)
          writer.WriteByte(value);
      });
      return output.WrittenSpan.ToArray();
    }
  }

  [Test]
  public void MalformedTotalsDecodeToNull()
  {
    var output = new System.Buffers.ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, 0, static (writer, _) => writer.WriteByte(1));
    Assert.That(BlobTotals.Decode(output.WrittenSpan.ToArray()), Is.Null);
  }

  [Test]
  public async Task AStoreThatIsInUseOrReplacedAnUnreadableRecordSavesNoTotals([Values] bool inUse)
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(KiB, 1));
    await files.UploadAsync("b", Bytes(KiB, 2));
    var store = host.Store("files");
    if (inUse)
      store.Acquire();
    else
    {
      store.Core.Records.Upsert(BlobKeys.OfBlob("a"), [1, 2, 3]);
      await files.UploadAsync("a", Bytes(2 * KiB, 3));
    }
    await host.StopAsync();
    using (var metadata = await OpenMetadataAsync())
      Assert.That(metadata.Tree.TryGet(BlobMetadata.TotalsKey(store.Id), out _), Is.False);
    await host.StartAgainAsync();
    Assert.That(host.Store("files").CountedRecords, Is.True);
    files = await host.Storage.GetContainerAsync("files");
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Bytes), Is.EqualTo((2L, (inUse ? 2L : 3L) * KiB)));
  }

  [Test]
  public async Task AnUnfinishedChangeSavesNoTotalsAndTheNextStartCountsWhatItFinishes()
  {
    await using var host = await TestServer.StartAsync(root.FullName, SmallVolumes());
    var files = await host.Storage.CreateContainerAsync("files", new BlobContainerOptions { Versioning = true });
    await files.UploadAsync("a", Bytes(KiB, 1));
    var store = host.Store("files");
    var key = BlobKeys.OfBlob("a");
    await FailingTree.RunAsync(store, async () => await Assert.ThrowsAsync<IOException>(() => files.UploadManyAsync([new("a", Bytes(3 * KiB, 2))])),
        before: written =>
        {
          if (written.AsSpan().SequenceEqual(key))
            throw new IOException("Injected");
        });
    Assert.That(store.HasUnfinishedChange, Is.True);
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.True);
    files = await host.Storage.GetContainerAsync("files");
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Bytes, statistics.Versions, statistics.VersionBytes), Is.EqualTo((1L, 3L * KiB, 1L, 1L * KiB)));
    await host.RestartAsync();
    Assert.That(host.Store("files").CountedRecords, Is.False);
  }
}
