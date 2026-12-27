using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>What a monitoring system collects: the counts are of what happened, never go down, and outlive no server.</summary>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class MetricsTests
{
  const int KiB = 1024;
  const int MiB = 1024 * KiB;
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("metrics-");

  [TearDown]
  public void Delete() => root.Delete(true);

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static string Text(Action<IBufferWriter<byte>> write)
  {
    var output = new ArrayBufferWriter<byte>();
    write(output);
    return Encoding.UTF8.GetString(output.WrittenSpan);
  }

  /// <summary>The samples of a server, by their names and labels as the text has them.</summary>
  internal static Dictionary<string, double> Collect(ZoneTreeBlobServer server) => Parse(Text(server.WriteMetrics));

  /// <summary>Reads the text as Prometheus does, and fails if it breaks the format.</summary>
  static Dictionary<string, double> Parse(string text)
  {
    Assert.That(text, Does.EndWith("\n").And.Not.Contain("\r"));
    var samples = new Dictionary<string, double>();
    var types = new Dictionary<string, string>();
    string family = null;
    foreach (var line in text[..^1].Split('\n'))
    {
      if (line.StartsWith("# HELP "))
      {
        family = line.Split(' ')[2];
        continue;
      }
      if (line.StartsWith("# TYPE "))
      {
        var parts = line.Split(' ');
        Assert.That(parts[2], Is.EqualTo(family), "A metric has one block.");
        types.Add(family, parts[3]);
        Assert.That(parts[3] == "counter", Is.EqualTo(family.EndsWith("_total")), family);
        continue;
      }
      var match = Regex.Match(line, """^([a-z_]+)(\{([a-z]+="([^"\\]|\\["\\n])*"(,|(?=\})))+\})? (\S+)$""");
      Assert.That(match.Success, line);
      var name = match.Groups[1].Value;
      Assert.That(types[family] == "histogram" ? Regex.Replace(name, "_(bucket|sum|count)$", "") : name, Is.EqualTo(family), line);
      samples.Add(name + match.Groups[2].Value, double.Parse(match.Groups[6].Value, System.Globalization.CultureInfo.InvariantCulture));
    }
    return samples;
  }

  static string Requests(string operation, string result) => $$"""ztblob_requests_total{operation="{{operation}}",result="{{result}}"}""";
  static string Durations(string operation) => $$"""ztblob_request_duration_seconds_count{operation="{{operation}}"}""";

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name)
  {
    await using var download = await container.DownloadAsync(name);
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    return memory.ToArray();
  }

  [Test]
  public async Task RequestsAndStreamsCountByOperationAndResult()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("small", Bytes(100, 1));
    await files.UploadAsync("large", Bytes(3 * MiB, 2));
    Assert.That(await ReadAsync(files, "large"), Has.Length.EqualTo(3 * MiB));
    for (var i = 0; i < 3; ++i)
      await Assert.ThrowsAsync<BlobNotFoundException>(() => files.GetPropertiesAsync("missing"));
    await files.GetPropertiesAsync("small");
    await Assert.ThrowsAsync<BlobConditionFailedException>(() =>
        files.UploadAsync("small", Bytes(1, 1), new() { Conditions = new() { IfNoneMatch = "*" } }));

    // A stream counts as its reader's last read ends it, a moment after the reader has the bytes.
    await TestServer.WaitUntilAsync(() => Collect(host.Server).GetValueOrDefault(Requests("blob.extent.read", "ok")) >= 1);
    var samples = Collect(host.Server);
    Assert.That(samples[Requests("blob.head", "ok")], Is.EqualTo(1));
    Assert.That(samples[Requests("blob.head", "blob_missing")], Is.EqualTo(3));
    Assert.That(samples[Requests("blob.head", "handler_failed")], Is.Zero, "A rate needs the zero before the first failure.");
    Assert.That(samples[Durations("blob.head")], Is.EqualTo(1), "Failures would hide how long requests take.");
    Assert.That(samples["""ztblob_request_duration_seconds_bucket{operation="blob.head",le="+Inf"}"""], Is.EqualTo(1));
    Assert.That(samples[Requests("blob.put", "condition")], Is.EqualTo(1));
    Assert.That(samples.Keys, Has.None.Contains("blob.rename"), "Operations without a request add no series.");
    Assert.That(samples["ztblob_blobs_uploaded_total"], Is.EqualTo(2));
    Assert.That(samples["ztblob_uploaded_bytes_total"], Is.EqualTo(3 * MiB + 100));
    Assert.That(samples["ztblob_downloaded_bytes_total"], Is.EqualTo(3 * MiB));
    Assert.That(samples["ztblob_volumes_written_bytes_total"], Is.EqualTo(3 * MiB));
    Assert.That(samples["ztblob_connections_active"], Is.EqualTo(1));
    Assert.That(samples["ztblob_connections_opened_total"], Is.EqualTo(1));
    Assert.That(samples["""ztblob_flush_duration_seconds_count{target="journal"}"""], Is.Positive);
    Assert.That(samples["""ztblob_flush_duration_seconds_count{target="volume"}"""], Is.Positive);
    Assert.That(samples["ztblob_disk_size_bytes"], Is.GreaterThan(samples["ztblob_disk_free_bytes"]));
  }

  [Test]
  public void ErrorsThatAPeerNamesAddNoSeries()
  {
    var counts = new OperationCounts("blob.put");
    Assert.That(counts.Results(), Is.Empty);
    counts.Failed("made up");
    counts.Failed(null);
    counts.Failed("range");
    counts.Failed("null");
    Assert.That(counts.Results(), Is.EqualTo(new[] { ("ok", 0L), ("handler_failed", 2L), ("corrupt", 0L), ("argument", 2L) }));
    // Every code the server gives has a place of its own.
    foreach (var error in new Exception[] { new BlobContainerNotFoundException(""), new BlobContainerAlreadyExistsException(""), new BlobNotFoundException(""),
        new BlobUploadNotFoundException(""), new BlobConditionFailedException(""), new BlobCorruptionException(""), new BlobQuotaExceededException(""),
        new UnauthorizedAccessException(), new OperationCanceledException(), new InvalidDataException(), new InvalidOperationException() })
    {
      var one = new OperationCounts("blob.put");
      one.Failed(OperationCounts.CodeOf(error));
      Assert.That(one.Results().Single(result => result.Count != 0).Result, Is.Not.EqualTo("handler_failed"), error.GetType().Name);
    }
  }

  [Test]
  public async Task StreamsThatFailOrLoseTheirReaderSayWhy()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("bad", Bytes(300 * KiB, 1));
    var directory = host.ContainerDirectory("files");
    await host.StopAsync();
    var volume = Directory.GetFiles(directory, "*.volume").Single();
    await using (var file = File.Open(volume, FileMode.Open))
    {
      file.Position = BlobVolume.HeaderSize + BlobExtentFormat.HeaderLength(BlobKeys.OfBlob("bad").Length, 300 * KiB) + 70_000;
      var value = file.ReadByte();
      --file.Position;
      file.WriteByte((byte)(value ^ 0xFF));
    }
    await host.StartAgainAsync();
    files = await host.Storage.GetContainerAsync("files");

    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "bad"));
    string Reads() => string.Join("\n", Collect(host.Server).Where(sample => sample.Key.Contains("extent.read\",result")));
    await TestServer.WaitUntilAsync(() => Collect(host.Server).GetValueOrDefault(Requests("blob.extent.read", "corrupt")) >= 1, Reads);
    await TestServer.WaitUntilAsync(() => Collect(host.Server)["ztblob_requests_active"] == 0);

    // A reader that leaves early did not get what it asked for. One that read it all did, whether or not it asked for more.
    await files.UploadAsync("good", Bytes(300 * KiB, 2));
    await files.UploadAsync("small", Bytes(KiB, 3));
    var store = host.Store("files");
    var key = BlobKeys.OfBlob("good");
    var record = store.Core.Find(key);
    var extent = new OperationCounts("extent");
    var batch = new OperationCounts("batch");
    foreach (var length in new[] { 0, 1, 299 * KiB, 300 * KiB })
    {
      var started = Stopwatch.GetTimestamp();
      using (var stream = BlobExtentStream.Open(host.Database.Volumes, store.Id, key, record.WriteId, 0, record.Extents[0], 0, 300 * KiB, counted: new(extent, started)))
        stream.ReadExactly(new byte[length]);
      using (var stream = new BlobBatchStream(store, store.Acquire(), ["small"], count: new(batch, started)))
        stream.ReadExactly(new byte[Math.Min(length, 20)]);
    }
    Assert.That(extent.Results().Where(result => result.Count != 0), Is.EqualTo(new[] { ("ok", 1L), ("cancelled", 3L) }));
    Assert.That(batch.Results().Where(result => result.Count != 0), Is.EqualTo(new[] { ("cancelled", 4L) }));
    using (var stream = new BlobBatchStream(store, store.Acquire(), ["small"], count: new(batch, Stopwatch.GetTimestamp())))
      stream.CopyTo(Stream.Null);
    Assert.That(batch.Durations.Count, Is.EqualTo(1));
  }

  [Test]
  public async Task TotalsKeepTheTrafficOfDeletedContainers()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    using var stop = new CancellationTokenSource();
    // A counter that goes down reads as a restart, whose whole value counts again.
    var watch = Task.Run(() =>
    {
      var last = new Dictionary<string, double>();
      var reads = 0;
      do
      {
        foreach (var (name, value) in Collect(host.Server))
        {
          if (!Regex.IsMatch(name, @"_total\b|_bucket|_count|_sum"))
            continue;
          Assert.That(value, Is.GreaterThanOrEqualTo(last.GetValueOrDefault(name)), name);
          last[name] = value;
        }
        ++reads;
      } while (!stop.IsCancellationRequested);
      return reads;
    });
    await Parallel.ForAsync(0, 60, async (i, _) =>
    {
      var container = await host.Storage.CreateContainerAsync("c" + i);
      await container.UploadAsync("blob", Bytes(10 * KiB, i));
      await ReadAsync(container, "blob");
      await container.DeleteAsync("blob");
      await host.Storage.DeleteContainerAsync("c" + i);
    });
    await stop.CancelAsync();
    Assert.That(await watch, Is.GreaterThan(1));
    var samples = Collect(host.Server);
    Assert.That(samples["ztblob_containers"], Is.Zero);
    Assert.That(samples["ztblob_blobs_uploaded_total"], Is.EqualTo(60));
    Assert.That(samples["ztblob_blobs_downloaded_total"], Is.EqualTo(60));
    Assert.That(samples["ztblob_blobs_deleted_total"], Is.EqualTo(60));
    Assert.That(samples["ztblob_uploaded_bytes_total"], Is.EqualTo(600 * KiB));
  }

  [Test]
  public async Task SizesFollowTheContentsAndMaintenance()
  {
    var settings = new BlobStorageOptions
    {
      CompactionInterval = TimeSpan.FromHours(1),
      DownloadLease = TestServer.TestLease,
      VolumeSize = BlobStorageOptions.MinimumVolumeSize
    };
    await using var host = await TestServer.StartAsync(root.FullName, settings);
    var files = await host.Storage.CreateContainerAsync("files",
        new() { Versioning = true, Retention = new() { MaximumVersions = 0, Expiration = [new() { Prefix = "temp/", MaximumAge = TimeSpan.FromTicks(1) }] } });
    await files.UploadAsync("kept", Bytes(MiB, 1));
    await files.UploadAsync("kept", Bytes(2 * MiB, 2));
    var upload = await files.BeginUploadAsync("pending");
    await upload.UploadPartAsync(1, Bytes(300 * KiB, 3));
    var samples = Collect(host.Server);
    var statistics = await files.GetStatisticsAsync();
    Assert.That(samples["ztblob_blobs"], Is.EqualTo(1));
    Assert.That(samples["ztblob_blobs_size_bytes"], Is.EqualTo(2 * MiB));
    Assert.That(samples["ztblob_versions"], Is.EqualTo(1));
    Assert.That(samples["ztblob_versions_size_bytes"], Is.EqualTo(MiB));
    Assert.That(samples["ztblob_parts_size_bytes"], Is.EqualTo(300 * KiB));
    Assert.That(samples["ztblob_storage_size_bytes"], Is.EqualTo(statistics.StoredBytes));
    Assert.That(samples["ztblob_storage_reclaimable_bytes"], Is.Zero, "Every byte is in use but the header.");
    Assert.That(samples["ztblob_metadata_records{segment=\"memory\"}"], Is.Positive);
    Assert.That(samples.Keys, Has.None.StartsWith("ztblob_backup_last"));

    // The sweep lets the version go, and a manual compaction moves the rest out of its volume.
    await host.RunRoundsAsync();
    samples = Collect(host.Server);
    Assert.That(samples["""ztblob_expired_total{kind="version"}"""], Is.EqualTo(1));
    Assert.That(samples["""ztblob_expired_total{kind="blob"}"""], Is.Zero);
    Assert.That(samples["ztblob_versions"], Is.Zero);
    Assert.That(samples["ztblob_storage_reclaimable_bytes"], Is.GreaterThanOrEqualTo(MiB));
    Assert.That(samples["ztblob_maintenance_rounds_total"], Is.EqualTo(1));
    await host.Storage.Maintenance.CompactVolumesAsync();
    samples = Collect(host.Server);
    Assert.That(samples["ztblob_compaction_volumes_total"], Is.EqualTo(1));
    Assert.That(samples["ztblob_compaction_moved_bytes_total"], Is.GreaterThanOrEqualTo(2 * MiB + 300 * KiB));
    // The empty volume takes its space until its lease ends.
    Assert.That(samples["ztblob_storage_reclaimable_bytes"], Is.GreaterThanOrEqualTo(3 * MiB));
    await Task.Delay(TestServer.TestLease * 1.1);
    await host.RunRoundsAsync();
    samples = Collect(host.Server);
    Assert.That(samples["ztblob_storage_reclaimable_bytes"], Is.Zero);
    Assert.That(samples["ztblob_storage_size_bytes"], Is.EqualTo((await files.GetStatisticsAsync()).StoredBytes));

    // The time of the last backup is on the disk, so a restart does not raise an alarm.
    var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    await host.Storage.Backups.CreateAsync("daily");
    Assert.That(Collect(host.Server)["""ztblob_backups_total{result="ok"}"""], Is.EqualTo(1));
    await host.RestartAsync();
    samples = Collect(host.Server);
    Assert.That(samples["""ztblob_backups_total{result="ok"}"""], Is.Zero);
    Assert.That(samples["ztblob_backup_last_success_timestamp_seconds"], Is.InRange(before, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
  }

  [Test]
  public async Task AHaltedContainerAndADamagedRecordShow()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("bad", Bytes(100, 1));
    var key = BlobKeys.OfBlob("bad");
    host.Store("files").Core.Records.Upsert(key, [250, 1, 2, 3]);
    Assert.That(Collect(host.Server)["ztblob_records_damaged"], Is.Zero, "Nothing looks for damage.");
    await Assert.ThrowsAsync<BlobCorruptionException>(() => files.GetPropertiesAsync("bad"));
    var samples = Collect(host.Server);
    Assert.That(samples["ztblob_records_damaged"], Is.EqualTo(1));
    Assert.That(samples[Requests("blob.head", "corrupt")], Is.EqualTo(1));
    await files.DeleteAsync("bad");
    Assert.That(Collect(host.Server)["ztblob_records_damaged"], Is.Zero);

    Assert.That(Collect(host.Server)["ztblob_containers_halted"], Is.Zero);
    await FailingTree.RunAsync(host.Store("files"), async () => await Assert.ThrowsAsync<IOException>(() => files.UploadAsync("lost", Bytes(10, 1))),
        after: _ => throw new IOException("Injected"));
    samples = Collect(host.Server);
    Assert.That(samples["ztblob_containers_halted"], Is.EqualTo(1));
    Assert.That(samples[Requests("blob.put", "handler_failed")], Is.EqualTo(1));
  }

  [Test]
  public async Task AFailedFlushCountsApartFromTheTimesOfThoseThatWork()
  {
    var counts = new FlushCounts("volume");
    var fails = true;
    var flusher = new FlushCoalescer(() =>
    {
      if (fails)
        throw new IOException("Injected");
    }, counts);
    await Assert.ThrowsAsync<IOException>(() => flusher.FlushAsync(1));
    fails = false;
    await flusher.FlushAsync(1);
    Assert.That((counts.Failures, counts.Durations.Count), Is.EqualTo((1, 1)));
  }

  [Test]
  public async Task ConnectionsThatAreRefusedSayWhy()
  {
    // A connection is counted just before its place is free, so the two that end first may still take theirs.
    const int most = 3;
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.FullName,
      EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      Users = [ZoneTreeBlobUser.Create("ops", "secret", isAdmin: true)],
      MaxConnections = most
    });
    var port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
    ValueTask<ZoneTreeBlobClient> Login(string password) => ZoneTreeBlobClient.ConnectAsync(new() { UserName = "ops", Password = password, Port = port });
    double Refused(string reason) => Collect(server)[$$"""ztblob_connections_refused_total{reason="{{reason}}"}"""];

    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await Login("wrong"));
    await TestServer.WaitUntilAsync(() => Refused("login") == 1);
    using (var probe = new System.Net.Sockets.TcpClient())
      await probe.ConnectAsync(IPAddress.Loopback, port);
    await TestServer.WaitUntilAsync(() => Refused("closed") == 1);
    await using var first = await Login("secret");
    var opened = 1;
    var others = new List<ZoneTreeBlobClient>();
    try
    {
      await Assert.CatchAsync(async () =>
      {
        for (; opened <= most; ++opened)
          others.Add(await Login("secret"));
      });
      await TestServer.WaitUntilAsync(() => Refused("limit") >= 1);
    }
    finally
    {
      foreach (var other in others)
        await other.DisposeAsync();
    }
    Assert.That(opened, Is.LessThanOrEqualTo(most));
    var samples = Collect(server);
    Assert.That(samples["ztblob_connections_opened_total"], Is.EqualTo(opened));
    Assert.That(samples["""ztblob_connections_refused_total{reason="login"}"""], Is.EqualTo(1));
    Assert.That(samples["ztblob_draining"], Is.Zero);
    await server.DrainAsync(TimeSpan.Zero);
    Assert.That(Collect(server)["ztblob_draining"], Is.EqualTo(1));
  }

  [TestCase(false)]
  [TestCase(true)]
  public async Task ContainersReportByNameOnlyWhenAsked(bool containers)
  {
    const string name = "a \"quoted\" back\\slash é 🗄";
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.FullName,
      EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      Users = [ZoneTreeBlobUser.Create("ops", "secret", isAdmin: true)],
      ContainerMetrics = containers
    });
    await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
    {
      UserName = "ops", Password = "secret", Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
    });
    var files = await client.CreateContainerAsync(name, new() { Quota = new() { MaximumBytes = MiB } });
    await client.CreateContainerAsync("second");
    await files.UploadAsync("blob", Bytes(10 * KiB, 1));
    var samples = Collect(server);
    if (!containers)
    {
      Assert.That(samples.Keys, Has.None.Contains("quoted").And.None.Contains("second\""));
      return;
    }
    const string label = """{container="a \"quoted\" back\\slash é 🗄"}""";
    Assert.That(samples["ztblob_container_blobs" + label], Is.EqualTo(1));
    Assert.That(samples["ztblob_container_blobs_size_bytes" + label], Is.EqualTo(10 * KiB));
    Assert.That(samples["ztblob_container_uploaded_bytes_total" + label], Is.EqualTo(10 * KiB));
    Assert.That(samples["ztblob_container_quota_size_bytes" + label], Is.EqualTo(MiB));
    Assert.That(samples.Keys, Has.None.StartsWith("ztblob_container_quota_blobs"));
    Assert.That(samples.Keys, Has.None.EqualTo("""ztblob_container_quota_size_bytes{container="second"}"""));
    Assert.That(samples["""ztblob_container_blobs{container="second"}"""], Is.Zero);
  }

  [Test]
  public async Task AMeterListenerGetsWhatTheTextHas()
  {
    await using var host = await TestServer.StartAsync(Path.Combine(root.FullName, "one"));
    await using var other = await TestServer.StartAsync(Path.Combine(root.FullName, "two"));
    var observed = new Dictionary<string, double>();
    var recorded = new Dictionary<string, int>();
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, self) =>
    {
      if (instrument.Meter.Name == ZoneTreeBlobServer.MeterName && instrument.Meter.Scope == host.Server)
        self.EnableMeasurementEvents(instrument);
    };
    static string Key(System.Diagnostics.Metrics.Instrument instrument, ReadOnlySpan<KeyValuePair<string, object>> tags)
    {
      var labels = string.Join(",", tags.ToArray().Select(tag => $"{tag.Key}=\"{tag.Value}\""));
      return PrometheusText.NameOf(instrument.Name, instrument.Unit, instrument is ObservableCounter<long>) + (labels.Length == 0 ? "" : $"{{{labels}}}");
    }
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => observed.Add(Key(instrument, tags), value));
    listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
    {
      Assert.That(value, Is.InRange(0, 30));
      lock (recorded)
        recorded[Key(instrument, tags)] = recorded.GetValueOrDefault(Key(instrument, tags)) + 1;
    });
    listener.Start();
    var files = await host.Storage.CreateContainerAsync("files");
    for (var i = 0; i < 5; ++i)
      await files.UploadAsync("blob" + i, Bytes(100 * KiB, i));
    await other.Storage.CreateContainerAsync("elsewhere");

    var samples = Collect(host.Server);
    listener.RecordObservableInstruments();
    var changing = new[] { "ztblob_metadata", "ztblob_disk", "ztblob_flush", "ztblob_request_duration" };
    Dictionary<string, double> Stable(Dictionary<string, double> values)
        => values.Where(sample => !changing.Any(sample.Key.StartsWith)).ToDictionary();
    Assert.That(Stable(observed), Is.EquivalentTo(Stable(samples)));
    Assert.That(observed["ztblob_containers"], Is.EqualTo(1));
    lock (recorded)
    {
      Assert.That(recorded["""ztblob_request_duration_seconds{operation="blob.put"}"""], Is.EqualTo(5));
      Assert.That(recorded.Keys, Has.Some.StartsWith("ztblob_flush_duration_seconds"));
    }

    // A closed server reports nothing, rather than failing its host's exporter.
    var server = host.Server;
    await host.StopAsync();
    observed.Clear();
    listener.RecordObservableInstruments();
    Assert.That(observed, Is.Empty);
    Assert.Throws<ObjectDisposedException>(() => server.WriteMetrics(new ArrayBufferWriter<byte>()));
  }

  [Test]
  public async Task CollectingWhileAServerClosesIsSafe()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    using var stop = new CancellationTokenSource();
    for (var round = 0; round < 5; ++round)
    {
      var server = host.Server;
      var files = await host.Storage.GetOrCreateContainerAsync("files");
      await files.UploadAsync("blob", Bytes(100 * KiB, round));
      var collectors = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
      {
        while (true)
        {
          try { Collect(server); }
          catch (ObjectDisposedException) { return; }
        }
      })).ToArray();
      await host.RestartAsync();
      await Task.WhenAll(collectors).WaitAsync(TimeSpan.FromSeconds(30));
    }
  }

  [Test]
  public void TheTextFollowsTheFormat()
  {
    var histogram = new LatencyHistogram();
    foreach (var seconds in new[] { 0, 3, 3, 100 })
      histogram.Record(Stopwatch.GetTimestamp() - seconds * Stopwatch.Frequency);
    var text = Text(output =>
    {
      var writer = new PrometheusText(output);
      writer.Family("a_total", "counter", "Back\\slash\nand line.");
      writer.Sample("a_total", long.MaxValue, new KeyValuePair<string, object>("x", "1\"2\\3\n4"), new KeyValuePair<string, object>("y", null));
      writer.Sample("a_total", 0.00005);
      writer.Family("b_seconds", "histogram", "Times.");
      writer.Histogram("b_seconds", histogram, new("of", "it"));
      writer.Flush();
    });
    Assert.That(text, Does.StartWith("""
        # HELP a_total Back\\slash\nand line.
        # TYPE a_total counter
        a_total{x="1\"2\\3\n4",y=""} 9223372036854775807
        a_total 0.00005
        # HELP b_seconds Times.
        # TYPE b_seconds histogram
        b_seconds_bucket{of="it",le="0.00005"}
        """));
    Assert.That(text, Does.Contain("""
        b_seconds_bucket{of="it",le="2.5"} 1
        b_seconds_bucket{of="it",le="5"} 3
        """));
    Assert.That(text, Does.Contain("""
        b_seconds_bucket{of="it",le="60"} 3
        b_seconds_bucket{of="it",le="+Inf"} 4
        b_seconds_sum{of="it"} 106.
        """));
    Assert.That(text, Does.EndWith("b_seconds_count{of=\"it\"} 4\n"));
    Assert.That(PrometheusText.NameOf("ztblob.uploaded", "By", counts: true), Is.EqualTo("ztblob_uploaded_bytes_total"));
    Assert.That(PrometheusText.NameOf("ztblob.blobs", "{blob}", counts: false), Is.EqualTo("ztblob_blobs"));
  }
}
