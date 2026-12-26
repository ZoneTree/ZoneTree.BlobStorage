using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server.Daemon;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>Backups that the side which keeps them pulls from a server.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BackupPullTests
{
  const int KiB = 1024;
  const int MiB = 1024 * KiB;
  const string Secret = "keeper-secret-0123456789";
  static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

  DirectoryInfo root;
  TestServer host;
  BlobBackupLocation location;

  string Pulled => Path.Combine(root.FullName, "pulled");
  int Port => ((IPEndPoint)host.Server.LocalEndPoints[0]).Port;

  [SetUp]
  public async Task Start()
  {
    root = Directory.CreateTempSubdirectory("pull-");
    location = BlobBackupLocation.InDirectory(Pulled);
    host = await TestServer.StartAsync(Path.Combine(root.FullName, "source"), Settings());
    await AddKeeperAsync();
  }

  [TearDown]
  public async Task Delete()
  {
    await host.DisposeAsync();
    root.Delete(true);
  }

  Task AddKeeperAsync() => host.Server.CreateUserAsync("keeper", Secret, new() { CanBackUp = true });

  static BlobStorageOptions Settings() => new()
  {
    CompactionInterval = TimeSpan.FromHours(1),
    DownloadLease = TestServer.TestLease,
    VolumeSize = BlobStorageOptions.MinimumVolumeSize
  };

  ZoneTreeBlobClientOptions Login(string name = "keeper", string password = Secret) => new() { Port = Port, UserName = name, Password = password };

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static async Task<byte[]> ReadAsync(IBlobContainer files, string name)
  {
    await using var download = await files.DownloadAsync(name);
    using var content = new MemoryStream();
    await download.Content.CopyToAsync(content);
    return content.ToArray();
  }

  /// <summary>Restores a backup and compares its blobs. Those that may have come during the backup are only read.</summary>
  async Task CheckAsync(string backup, IReadOnlyDictionary<string, byte[]> expected, IReadOnlyDictionary<string, byte[]> later = null, BlobBackupLocation from = null)
  {
    var target = Path.Combine(root.FullName, "restored-" + Guid.NewGuid().ToString("N"));
    await (from ?? location).RestoreAsync(backup, target, Settings());
    await using var restored = await TestServer.StartAsync(target, Settings());
    var files = await restored.Storage.GetContainerAsync("files");
    List<string> names = [];
    await foreach (var blob in files.EnumerateAsync())
      names.Add(blob.Name);
    Assert.That(expected.Keys.Except(names), Is.Empty);
    if (later == null)
      Assert.That(names, Has.Count.EqualTo(expected.Count));
    foreach (var name in names)
      Assert.That((await ReadAsync(files, name)).AsSpan().SequenceEqual((later ?? expected)[name]), Is.True, name);
  }

  string[] Stored(string kind) => Directory.Exists(Path.Combine(Pulled, kind))
      ? [.. Directory.EnumerateFiles(Path.Combine(Pulled, kind), "*", SearchOption.AllDirectories).Where(file => !Path.GetFileName(file).StartsWith('.'))] : [];

  [Test]
  public async Task EachPullCopiesOnlyWhatChanged()
  {
    var files = await host.Storage.CreateContainerAsync("files");
    await host.Storage.CreateContainerAsync("temporary", new() { ExcludedFromBackups = true });
    Dictionary<string, byte[]> first = [];
    foreach (var i in Enumerable.Range(0, 3000))
      first[$"small/{i:D5}"] = Bytes(200, i);
    foreach (var i in Enumerable.Range(0, 5))
      first[$"large/{i}"] = Bytes(4 * MiB, i);
    foreach (var (name, content) in first)
      await files.UploadAsync(name, content);
    var one = await location.PullAsync(Login(), "one");
    Assert.That((one.Blobs, one.Containers), Is.EqualTo((first.Count, 2)));
    Assert.That(one.SentBytes, Is.GreaterThan(20 * MiB));
    // The server reads its records again, and sends none.
    var two = await location.PullAsync(Login(), "two");
    Assert.That((two.SentBytes, two.Size), Is.EqualTo((0L, one.Size)));

    var later = new Dictionary<string, byte[]>(first) { ["small/01500"] = Bytes(300, 9), ["large/new"] = Bytes(MiB, 9) };
    later.Remove("small/00007");
    await files.UploadAsync("small/01500", later["small/01500"]);
    await files.UploadAsync("large/new", later["large/new"]);
    await files.DeleteAsync("small/00007");
    Assert.That((await location.PullAsync(Login(), "three")).SentBytes, Is.InRange(MiB, 3 * MiB));
    Assert.That((await location.ListAsync()).Select(backup => backup.Name), Is.EqualTo(new[] { "three", "two", "one" }));
    await Assert.ThrowsAsync<InvalidOperationException>(() => location.PullAsync(Login(), "three"));
    foreach (var name in new[] { "one", "three" })
      await location.VerifyAsync(name);
    await host.StopAsync();
    await CheckAsync("one", first);
    await CheckAsync("three", later);
  }

  [Test]
  public async Task PullsAndTheServersOwnBackupsRunAtOnceUnderWrites()
  {
    var files = await host.Storage.CreateContainerAsync("files");
    var written = new Dictionary<string, byte[]>();
    using var stop = new CancellationTokenSource();
    var writers = Enumerable.Range(0, 6).Select(writer => Task.Run(async () =>
    {
      for (var i = 0; !stop.IsCancellationRequested; ++i)
      {
        var (name, content) = ($"{writer}/{i:D6}", Bytes(i % 5 == 0 ? 700 * KiB : i % 2 == 0 ? 20 * KiB : 500, writer * 100_000 + i));
        await files.UploadAsync(name, content);
        lock (written)
          written.Add(name, content);
      }
    })).ToArray();
    var second = BlobBackupLocation.InDirectory(Path.Combine(root.FullName, "second"));
    var own = BlobBackupLocation.InDirectory(Path.Combine(root.FullName, "source", "backups"));
    List<Dictionary<string, byte[]>> before = [];
    for (var i = 0; i < 4; ++i)
    {
      lock (written)
        before.Add(new(written));
      await Task.WhenAll(location.PullAsync(Login(), $"b{i}"), second.PullAsync(Login(), $"b{i}"), host.Storage.Backups.CreateAsync($"b{i}"),
          host.Storage.Maintenance.CompactVolumesAsync()).WaitAsync(Timeout);
    }
    await stop.CancelAsync();
    await Task.WhenAll(writers).WaitAsync(Timeout);
    await host.StopAsync();
    foreach (var from in new[] { location, second, own })
      foreach (var i in new[] { 0, 3 })
      {
        await from.VerifyAsync($"b{i}");
        await CheckAsync($"b{i}", before[i], written, from);
      }
  }

  [Test]
  public async Task ACutOffPullFreesTheServerAndTheNextOneGoesOn()
  {
    var files = await host.Storage.CreateContainerAsync("files");
    Dictionary<string, byte[]> blobs = [];
    foreach (var i in Enumerable.Range(0, 12))
      await files.UploadAsync($"{i}", blobs[$"{i}"] = Bytes(5 * MiB, i));
    var slow = new BlobBackupOptions { MaximumBytesPerSecond = 20 * MiB };
    using (var cancel = new CancellationTokenSource())
    {
      var pull = location.PullAsync(Login(), options: slow, cancellationToken: cancel.Token);
      await TestServer.WaitUntilAsync(() => Stored("volumes").Length >= 1);
      await cancel.CancelAsync();
      Assert.That(async () => await pull, Throws.InstanceOf<OperationCanceledException>());
    }
    Assert.That(await location.ListAsync(), Is.Empty);
    var stored = Stored("volumes").Length;

    // Nothing holds the volumes of the deleted blobs any more.
    foreach (var i in Enumerable.Range(0, 6))
    {
      await files.DeleteAsync($"{i}");
      blobs.Remove($"{i}");
    }
    await host.Storage.Maintenance.CompactVolumesAsync();
    await Task.Delay(TestServer.TestLease * 1.1);
    await host.RunRoundsAsync();
    Assert.That((await files.GetStatisticsAsync()).StoredBytes, Is.LessThan(35L * MiB));

    // The server stops during the next one.
    var second = location.PullAsync(Login(), options: slow);
    await TestServer.WaitUntilAsync(() => Stored("volumes").Length > stored);
    await host.StopAsync().WaitAsync(Timeout);
    var error = await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(Timeout));
    Assert.That(error.Message, Does.Contain("127.0.0.1"));
    await host.StartAgainAsync();
    await AddKeeperAsync();
    var done = await location.PullAsync(Login(), "done").WaitAsync(Timeout);
    Assert.That(done.SentBytes, Is.LessThan(done.Size));
    await CheckAsync("done", blobs);
    // What the cut-off ones copied in vain is gone.
    Assert.That(Stored("volumes"), Has.Length.LessThanOrEqualTo(8));
  }

  [Test]
  public async Task TheLoginCanOnlyBackUp()
  {
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(100, 1));
    var error = await Assert.ThrowsAsync<IOException>(() => location.PullAsync(Login("alice", "alice-secret-0123456789")));
    Assert.That(error.Message, Does.Contain("permission"));
    error = await Assert.ThrowsAsync<IOException>(() => location.PullAsync(Login(password: "wrong")));
    Assert.That(error.InnerException, Is.InstanceOf<UnauthorizedAccessException>());
    Assert.That(Directory.Exists(Pulled), Is.False, "A pull that is refused leaves nothing behind.");

    await using var keeper = await host.ConnectAsAsync("keeper", Secret);
    Assert.That(await keeper.GetContainerNamesAsync(), Is.Empty);
    foreach (var refused in new Func<Task>[]
    {
      () => keeper.GetContainerAsync("files"), () => keeper.CreateContainerAsync("mine"), () => keeper.DeleteContainerAsync("files"),
      () => keeper.GetUsersAsync(), () => keeper.Backups.CreateAsync(), () => keeper.Backups.ListAsync(), () => keeper.Maintenance.CompactAsync()
    })
      Assert.That(async () => await refused(), Throws.InstanceOf<UnauthorizedAccessException>().Or.InstanceOf<BlobContainerNotFoundException>());
    // An administrator may too, and a grant that goes ends at once.
    await location.PullAsync(Login("ops", "ops-secret-0123456789"));
    var snapshot = await keeper.Backups.Feed.BeginAsync(new(default, new Dictionary<long, long>()), default);
    await host.Server.SetPermissionsAsync("keeper", new());
    Assert.That(async () => await keeper.Backups.Feed.ReadVolumesAsync(snapshot.Id, default), Throws.Exception);
    await Assert.ThrowsAsync<IOException>(() => location.PullAsync(Login()));
  }

  [Test]
  public async Task AConnectionHoldsOneSnapshotAndReadsOnlyThat()
  {
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(MiB, 1));
    await using var keeper = await host.ConnectAsAsync("keeper", Secret);
    var feed = keeper.Backups.Feed;
    var none = new KnownRecords(default, new Dictionary<long, long>());
    var snapshot = await feed.BeginAsync(none, default);
    await Assert.ThrowsAsync<InvalidOperationException>(() => feed.BeginAsync(none, default));
    await Assert.ThrowsAsync<InvalidOperationException>(() => feed.ReadVolumesAsync(Guid.NewGuid(), default));
    var volume = (await feed.ReadVolumesAsync(snapshot.Id, default)).Single();
    foreach (var (wrong, start, end) in new[]
    {
      (volume with { Number = 99 }, 0, 1), (volume with { Identity = 1 }, 0, 1), (volume, -1, 1), (volume, 1, 1), (volume, 0, volume.Length + 1)
    })
      Assert.That(async () =>
      {
        await using var stream = await feed.OpenPieceAsync(snapshot.Id, wrong, start, end, default);
        await stream.ReadExactlyAsync(new byte[1]);
      }, Throws.Exception);
    // The records go once.
    await using (var records = await feed.OpenRecordsAsync(snapshot.Id, default, default))
      await records.CopyToAsync(Stream.Null);
    Assert.That(async () =>
    {
      await using var again = await feed.OpenRecordsAsync(snapshot.Id, default, default);
      await again.ReadExactlyAsync(new byte[1]);
    }, Throws.Exception);
    await feed.EndAsync(snapshot.Id, completed: false, default);
    await Assert.ThrowsAsync<InvalidOperationException>(() => feed.ReadVolumesAsync(snapshot.Id, default));
    await feed.BeginAsync(none, default);
  }

  [Test]
  public async Task OnlyOneServerAndOneProcessUseADirectory()
  {
    await (await host.Storage.CreateContainerAsync("files")).UploadAsync("a", Bytes(100, 1));
    await location.PullAsync(Login(), "first");
    await using (var other = await TestServer.StartAsync(Path.Combine(root.FullName, "other"), Settings()))
    {
      ZoneTreeBlobClientOptions login = new() { Port = ((IPEndPoint)other.Server.LocalEndPoints[0]).Port, UserName = "ops", Password = "ops-secret-0123456789" };
      var error = await Assert.ThrowsAsync<InvalidOperationException>(() => location.PullAsync(login));
      Assert.That(error.Message, Does.Contain("another storage"));
      await location.PullAsync(login, "taken", takeOver: true);
      await Assert.ThrowsAsync<InvalidOperationException>(() => location.PullAsync(Login()));
      await location.PullAsync(Login(), takeOver: true);
    }
    await location.UseAsync(false, async target =>
    {
      target.Reserve();
      foreach (var busy in new Func<Task>[] { () => location.PullAsync(Login()), () => location.DeleteAsync("first"), () => location.VerifyAsync("first", removeDamaged: true) })
      {
        var error = await Assert.ThrowsAsync<IOException>(() => busy());
        Assert.That(error.Message, Does.Contain("Another process"));
      }
      // Reading needs no one's leave.
      await location.VerifyAsync("first");
      return true;
    }, default);
    await location.DeleteAsync("first");
    Assert.That(await location.ListAsync(), Has.Count.EqualTo(2));
  }

  [TestCase("volumes")]
  [TestCase("records")]
  public async Task DamageInTheDirectoryIsRemovedThereAndPulledAgain(string kind)
  {
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(3 * MiB, 1));
    await location.PullAsync(Login(), "first");
    var file = Stored(kind).First();
    var bytes = File.ReadAllBytes(file);
    bytes[bytes.Length / 2] ^= 1;
    File.WriteAllBytes(file, bytes);
    await Assert.ThrowsAsync<InvalidDataException>(() => location.VerifyAsync());
    Assert.That(File.Exists(file), Is.True);
    await Assert.ThrowsAsync<InvalidDataException>(() => location.VerifyAsync(removeDamaged: true));
    Assert.That(File.Exists(file), Is.False);
    await location.PullAsync(Login(), "second");
    await location.VerifyAsync("first");

    await files.UploadAsync("b", Bytes(2 * MiB, 2));
    await location.PullAsync(Login(), "third");
    var stored = Stored("volumes").Sum(name => new FileInfo(name).Length);
    await location.DeleteAsync("third");
    Assert.That(Stored("volumes").Sum(name => new FileInfo(name).Length), Is.LessThan(stored));
    await Assert.ThrowsAsync<InvalidOperationException>(() => location.DeleteAsync("third"));
    await CheckAsync("second", new Dictionary<string, byte[]> { ["a"] = Bytes(3 * MiB, 1) });
  }

  [Test]
  public async Task APieceThatChangesOnItsWayFails()
  {
    var path = Path.Combine(root.FullName, "volume");
    var content = Bytes(100 * KiB, 1);
    File.WriteAllBytes(path, content);
    var piece = new VolumePiece(10, 90 * KiB);
    using var whole = new MemoryStream();
    await using (var source = new VolumePieces.Source(File.OpenHandle(path), "name", piece))
      await source.CopyToAsync(whole);
    async Task<byte[]> Read(byte[] sent, string name = "name")
    {
      using var received = new MemoryStream();
      await using var stream = new CheckedPiece(new MemoryStream(sent), name, piece);
      await stream.CopyToAsync(received);
      return received.ToArray();
    }
    var right = whole.ToArray();
    Assert.That(await Read(right), Is.EqualTo(right));
    Assert.That(right.AsSpan(0, (int)piece.Length).SequenceEqual(content.AsSpan(10, (int)piece.Length)), Is.True);
    await Assert.ThrowsAsync<IOException>(() => Read(right, "other"));
    await Assert.ThrowsAsync<IOException>(() => Read(right[..^1]));
    await Assert.ThrowsAsync<IOException>(() => Read([.. right, 0]));
    foreach (var at in new[] { 0, right.Length / 2, right.Length - 1 })
    {
      var wrong = right.ToArray();
      wrong[at] ^= 1;
      await Assert.ThrowsAsync<IOException>(() => Read(wrong));
    }
  }

  [Test]
  public async Task AServerPullsOnItsSchedule()
  {
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(MiB, 1));
    Task<TestServer> StartHomeAsync(TimeSpan interval) => TestServer.StartAsync(Path.Combine(root.FullName, "home"), Settings(),
        pulls: [new(Login(), new() { Location = location, Interval = interval, KeepLast = 2 })]);
    static double Metric(TestServer server, string name) => MetricsTests.Collect(server.Server).GetValueOrDefault(name, double.NaN);
    var ok = $$"""ztblob_pulls_total{location="{{Pulled}}",result="ok"}""";
    var last = $$"""ztblob_pull_last_success_timestamp_seconds{location="{{Pulled}}"}""";
    var failed = $$"""ztblob_pulls_total{location="{{Pulled}}",result="failed"}""";

    Assert.That(Metric(host, "ztblob_backup_last_pulled_timestamp_seconds"), Is.NaN);
    await using (var home = await StartHomeAsync(TimeSpan.FromSeconds(1)))
    {
      await TestServer.WaitUntilAsync(() => Metric(home, ok) >= 4);
      var backups = await location.ListAsync();
      Assert.That(backups, Has.Count.InRange(2, 3));
      // The server knows that no record changed, and reads none.
      Assert.That(backups[0].SentBytes, Is.Zero);
      Assert.That(Metric(host, "ztblob_backup_last_pulled_timestamp_seconds"), Is.GreaterThan(0));
    }
    var newest = (await location.ListAsync())[0].CreatedAt;
    // One that is not due waits. The last one is still known.
    await using (var home = await StartHomeAsync(TimeSpan.FromHours(1)))
    {
      await Task.Delay(500);
      Assert.That((await location.ListAsync())[0].CreatedAt, Is.EqualTo(newest));
      Assert.That(Metric(home, last), Is.GreaterThan(0));
    }
    // The disk with the backups is gone. A new full backup would go to the one below it.
    Directory.Move(Pulled, Pulled + "-away");
    await using (var home = await StartHomeAsync(TimeSpan.FromSeconds(1)))
    {
      await TestServer.WaitUntilAsync(() => Metric(home, failed) >= 1);
      Assert.That(Directory.Exists(Pulled), Is.False);
      Directory.Move(Pulled + "-away", Pulled);
      await TestServer.WaitUntilAsync(async () => (await location.ListAsync())[0].CreatedAt > newest);
    }
    await CheckAsync(null, new Dictionary<string, byte[]> { ["a"] = Bytes(MiB, 1) });
  }

  [Test]
  public async Task TheCommandPullsWithoutAServerHere()
  {
    await (await host.Storage.CreateContainerAsync("files")).UploadAsync("a", Bytes(MiB, 1));
    Task<int> Run(string password, params string[] args) => Cli.RunAsync(["backup", .. args], name => name == "ZTBLOBD_PULL_PASSWORD" ? password : null, default);
    string[] pull = ["pull", "--server", $"127.0.0.1:{Port}", "--user", "keeper", "--directory", Pulled];
    Assert.That(await Run(null, pull), Is.EqualTo(2), "It has no password.");
    Assert.That(await Run(Secret, pull[..5]), Is.EqualTo(2), "It has no directory.");
    // A test has no terminal, as cron has none.
    Assert.That(await Run(Secret, pull), Is.EqualTo(1));
    Assert.That(Directory.Exists(Pulled), Is.False);
    Assert.That(await Run(Secret, [.. pull, "--take-over", "--name", "first"]), Is.Zero);
    foreach (var _ in new int[3])
      Assert.That(await Run(Secret, [.. pull, "--keep-last", "2"]), Is.Zero);
    Assert.That(await location.ListAsync(), Has.Count.EqualTo(3));
    Assert.That(await Run(null, "list", "--from", Pulled), Is.Zero);
    Assert.That(await Run(null, "verify", "--from", Pulled, "--remove-damaged"), Is.Zero);
    Assert.That(await Run(null, "delete", "--from", Pulled, "--name", "first"), Is.Zero);
    Assert.That(await Run(null, "delete", "--from", Pulled, "--name", "first"), Is.EqualTo(1));
    Assert.That(await location.ListAsync(), Has.Count.EqualTo(2));
  }

  [Test]
  public async Task APullGoesOverTls()
  {
    using var authority = TestCertificates.Authority("Pull test CA");
    using var certificate = TestCertificates.Server(authority);
    using var trusted = TestCertificates.Public(authority);
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Path.Combine(root.FullName, "secure"),
      EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      TlsCertificate = certificate,
      Users = [ZoneTreeBlobUser.Create("ops", Secret, isAdmin: true), ZoneTreeBlobUser.Create("keeper", Secret, canBackUp: true)]
    });
    ZoneTreeBlobClientOptions Secure(string name, bool trusts = true) => new()
    {
      Port = ((IPEndPoint)server.LocalEndPoints[0]).Port, UserName = name, Password = Secret, UseTls = true, TlsRootCertificate = trusts ? trusted : null
    };
    var content = Bytes(3 * MiB, 1);
    await using (var ops = await ZoneTreeBlobClient.ConnectAsync(Secure("ops")))
      await (await ops.CreateContainerAsync("files")).UploadAsync("a", content);
    await Assert.ThrowsAsync<IOException>(() => location.PullAsync(Secure("keeper", trusts: false)));
    await location.PullAsync(Secure("keeper"), "first");
    await CheckAsync("first", new Dictionary<string, byte[]> { ["a"] = content });
  }

  [Test]
  public async Task UnsuitableSettingsAreRefused()
  {
    var remote = BlobBackupLocation.OnServer(Login(), "main");
    Assert.That(() => remote.PullAsync(Login()), Throws.InstanceOf<InvalidOperationException>());
    Assert.That(() => remote.DeleteAsync("a"), Throws.InstanceOf<InvalidOperationException>());
    Assert.That(() => remote.VerifyAsync(removeDamaged: true), Throws.InstanceOf<InvalidOperationException>());
    Assert.That(() => location.PullAsync(Login(), "../a"), Throws.InstanceOf<ArgumentException>());
    Assert.That(() => location.PullAsync(Login(), options: new() { Location = location }), Throws.InstanceOf<ArgumentException>());
    Assert.That(() => location.PullAsync(Login(), options: new() { Interval = TimeSpan.FromDays(1) }), Throws.InstanceOf<ArgumentException>());
    var day = TimeSpan.FromDays(1);
    foreach (var pulls in new BlobBackupPull[][]
    {
      [new(Login(), new() { Location = location })],
      [new(Login(), new() { Interval = day })],
      [new(Login(), new() { Location = remote, Interval = day })],
      [new(Login(), new() { Location = BlobBackupLocation.InDirectory(Path.Combine(root.FullName, "home", "backups")), Interval = day })],
      [new(Login(), new() { Location = location, Interval = day }), new(Login(), new() { Location = location, Interval = day })]
    })
      await Assert.ThrowsAsync<ArgumentException>(() => TestServer.StartAsync(Path.Combine(root.FullName, "home"), pulls: pulls));
    Assert.That(Directory.Exists(Path.Combine(root.FullName, "home")), Is.False);
  }
}
