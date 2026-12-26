using System.Net;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>Backups to a directory and to another server, which share everything but the location.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
[TestFixture(false)]
[TestFixture(true)]
public sealed class BackupLocationTests(bool remote)
{
  const int KiB = 1024;
  const int MiB = 1024 * KiB;
  static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

  DirectoryInfo root;
  TestServer vault;
  BlobBackupLocation location;

  string Source => Path.Combine(root.FullName, "source");
  string Vault => Path.Combine(root.FullName, "vault");

  [SetUp]
  public async Task StartVault()
  {
    root = Directory.CreateTempSubdirectory("location-");
    vault = remote ? await TestServer.StartAsync(Vault) : null;
    location = Locate();
  }

  [TearDown]
  public async Task Delete()
  {
    if (vault != null)
      await vault.DisposeAsync();
    root.Delete(true);
  }

  BlobBackupLocation Locate(string name = "main") => remote ? BlobBackupLocation.OnServer(new()
  {
    Port = ((IPEndPoint)vault.Server.LocalEndPoints[0]).Port,
    UserName = "bob",
    Password = "bob-secret-0123456789"
  }, name) : BlobBackupLocation.InDirectory(Path.Combine(Vault, name));

  static BlobStorageOptions Settings(long volume = BlobStorageOptions.MinimumVolumeSize, SynchronousMode synchronous = SynchronousMode.Normal) => new()
  {
    CompactionInterval = TimeSpan.FromHours(1),
    DownloadLease = TestServer.TestLease,
    VolumeSize = volume,
    Synchronous = synchronous
  };

  Task<TestServer> StartAsync(BlobBackupOptions options = null, string path = null)
      => TestServer.StartAsync(path ?? Source, Settings(), backup: options ?? new() { Location = location });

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

  /// <summary>Restores a backup and compares every blob of the container with what it should be.</summary>
  async Task CheckAsync(string backup, Dictionary<string, byte[]> expected, BlobBackupLocation from = null)
  {
    var target = Path.Combine(root.FullName, "restored-" + Guid.NewGuid().ToString("N"));
    await (from ?? location).RestoreAsync(backup, target, Settings());
    await using var restored = await TestServer.StartAsync(target, Settings());
    var files = await restored.Storage.GetContainerAsync("files");
    List<string> names = [];
    await foreach (var blob in files.EnumerateAsync())
      names.Add(blob.Name);
    Assert.That(names, Is.EquivalentTo(expected.Keys));
    foreach (var (name, content) in expected)
      Assert.That(await ReadAsync(files, name), Is.EqualTo(content), name);
  }

  /// <summary>The objects at the location, none before the first backup creates it.</summary>
  async Task<List<string>> ObjectsAsync(string prefix = "")
  {
    try { return await location.UseAsync(false, target => ObjectsAsync(target, prefix), default); }
    catch (DirectoryNotFoundException) { return []; }
  }

  static async Task<List<string>> ObjectsAsync(IBackupTarget target, string prefix)
  {
    List<string> names = [];
    foreach (var part in new[] { BackupNames.Points, BackupNames.Records, BackupNames.Volumes })
      await foreach (var item in target.ListAsync(part, default))
        if (item.Name.StartsWith(prefix, StringComparison.Ordinal))
          names.Add(item.Name);
    return names;
  }

  Task ChangeAsync(Func<IBackupTarget, Task> change) => location.UseAsync(false, async target =>
  {
    await change(target);
    return true;
  }, default);

  [Test]
  public async Task EachBackupSendsOnlyWhatChangedAndRestoresItsOwnMoment()
  {
    await using var host = await StartAsync();
    var files = await host.Storage.CreateContainerAsync("files");
    Dictionary<string, byte[]> first = [];
    foreach (var i in Enumerable.Range(0, 3000))
      first[$"small/{i:D5}"] = Bytes(200, i);
    foreach (var i in Enumerable.Range(0, 5))
      first[$"large/{i}"] = Bytes(4 * MiB, i);
    foreach (var (name, content) in first)
      await files.UploadAsync(name, content);
    var one = await host.Storage.Backups.CreateAsync("one");
    Assert.That(one.Blobs, Is.EqualTo(first.Count));
    Assert.That(one.SentBytes, Is.GreaterThan(20 * MiB));
    Assert.That(one.Size, Is.GreaterThan(20 * MiB));

    // Nothing changed.
    var two = await host.Storage.Backups.CreateAsync("two");
    Assert.That((two.SentBytes, two.Size, two.Blobs), Is.EqualTo((0L, one.Size, one.Blobs)));
    // The same after a restart, which has to read the records again.
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    Assert.That((await host.Storage.Backups.CreateAsync("three")).SentBytes, Is.LessThan(300 * KiB));

    var later = new Dictionary<string, byte[]>(first) { ["small/01500"] = Bytes(300, 9), ["large/new"] = Bytes(MiB, 9) };
    later.Remove("small/00007");
    await files.UploadAsync("small/01500", later["small/01500"]);
    await files.UploadAsync("large/new", later["large/new"]);
    await files.DeleteAsync("small/00007");
    var four = await host.Storage.Backups.CreateAsync("four");
    Assert.That(four.SentBytes, Is.InRange(MiB, 3 * MiB));

    Assert.That((await host.Storage.Backups.ListAsync()).Select(backup => backup.Name), Is.EqualTo(new[] { "four", "three", "two", "one" }));
    Assert.That(await location.ListAsync(), Is.EqualTo(await host.Storage.Backups.ListAsync()));
    foreach (var name in new[] { "one", "four" })
      Assert.That((await host.Storage.Backups.VerifyAsync(name)).Name, Is.EqualTo(name));
    await host.StopAsync();
    await CheckAsync("one", first);
    await CheckAsync(null, later);
  }

  [Test]
  public async Task BackupsUnderWritesRestoreEveryBlobThatWasThere()
  {
    await using var host = await StartAsync();
    var files = await host.Storage.CreateContainerAsync("files");
    var written = new Dictionary<string, byte[]>();
    using var stop = new CancellationTokenSource();
    var writers = Enumerable.Range(0, 8).Select(writer => Task.Run(async () =>
    {
      for (var i = 0; !stop.IsCancellationRequested; ++i)
      {
        var (name, content) = ($"{writer}/{i:D6}", Bytes(i % 5 == 0 ? 700 * KiB : i % 2 == 0 ? 20 * KiB : 500, writer * 100_000 + i));
        await files.UploadAsync(name, content);
        lock (written)
          written.Add(name, content);
      }
    })).ToArray();
    List<(string Name, Dictionary<string, byte[]> Before)> backups = [];
    for (var i = 0; i < 6; ++i)
    {
      Dictionary<string, byte[]> before;
      lock (written)
        before = new(written);
      backups.Add(($"b{i}", before));
      await host.Storage.Backups.CreateAsync($"b{i}").WaitAsync(Timeout);
    }
    await stop.CancelAsync();
    await Task.WhenAll(writers).WaitAsync(Timeout);
    await host.StopAsync();
    foreach (var (name, before) in backups)
    {
      await location.VerifyAsync(name);
      var target = Path.Combine(root.FullName, "restored-" + name);
      await location.RestoreAsync(name, target, Settings());
      await using var restored = await TestServer.StartAsync(target, Settings());
      var copy = await restored.Storage.GetContainerAsync("files");
      List<string> names = [];
      await foreach (var blob in copy.EnumerateAsync())
        names.Add(blob.Name);
      Assert.That(before.Keys.Except(names), Is.Empty, name);
      // Also the blobs that came during the backup are whole, and not only those from before it.
      foreach (var blob in names)
        Assert.That((await ReadAsync(copy, blob)).AsSpan().SequenceEqual(written[blob]), Is.True, $"{name} {blob}");
    }
  }

  [Test]
  public async Task ACutOffBackupLeavesNoneAndTheNextOneGoesOn()
  {
    // Four volumes go at once, so three rounds of them take a second each.
    var slow = new BlobBackupOptions { Location = location, MaximumBytesPerSecond = 20 * MiB };
    await using var host = await StartAsync(slow);
    var files = await host.Storage.CreateContainerAsync("files");
    Dictionary<string, byte[]> blobs = [];
    foreach (var i in Enumerable.Range(0, 12))
      await files.UploadAsync($"{i}", blobs[$"{i}"] = Bytes(5 * MiB, i));
    using (var cancel = new CancellationTokenSource())
    {
      var backup = host.Server.Backups.CreateAsync(cancellationToken: cancel.Token);
      await TestServer.WaitUntilAsync(async () => (await ObjectsAsync(BackupNames.Volumes)).Count >= 1);
      await cancel.CancelAsync();
      Assert.That(async () => await backup, Throws.InstanceOf<OperationCanceledException>());
    }
    var sent = (await ObjectsAsync(BackupNames.Volumes)).Count;
    Assert.That(await location.ListAsync(), Is.Empty);
    await Assert.ThrowsAsync<InvalidOperationException>(() => location.RestoreAsync(null, Path.Combine(root.FullName, "none")));

    // The server stops during the next one, and leaves an unfinished file in a directory.
    var second = host.Storage.Backups.CreateAsync();
    await TestServer.WaitUntilAsync(async () => (await ObjectsAsync(BackupNames.Volumes)).Count > sent);
    await host.Server.DisposeAsync().AsTask().WaitAsync(Timeout);
    Assert.That(async () => await second, Throws.Exception);
    sent = (await ObjectsAsync(BackupNames.Volumes)).Count;
    if (!remote)
      File.WriteAllText(Path.Combine(Vault, "main", ".pending-left"), "partial");
    await host.StopAsync();
    await using var again = await StartAsync();
    var completed = await again.Storage.Backups.CreateAsync("done").WaitAsync(Timeout);
    Assert.That(completed.SentBytes, Is.LessThan(completed.Size - sent * 5L * MiB), "Each volume holds one blob here.");
    if (!remote)
      Assert.That(File.Exists(Path.Combine(Vault, "main", ".pending-left")), Is.False);
    await CheckAsync("done", blobs);
  }

  [Test]
  public async Task AVaultThatStopsFailsTheBackupAndTheNextOneGoesOn()
  {
    if (!remote)
      Assert.Ignore("A directory does not stop.");
    await using var host = await StartAsync(new() { Location = location, MaximumBytesPerSecond = 20 * MiB });
    var files = await host.Storage.CreateContainerAsync("files");
    Dictionary<string, byte[]> blobs = [];
    foreach (var i in Enumerable.Range(0, 8))
      await files.UploadAsync($"{i}", blobs[$"{i}"] = Bytes(5 * MiB, i));
    var backup = host.Storage.Backups.CreateAsync();
    await TestServer.WaitUntilAsync(async () => (await ObjectsAsync(BackupNames.Volumes)).Count >= 1);
    await vault.StopAsync();
    Assert.That(async () => await backup.WaitAsync(Timeout), Throws.InstanceOf<IOException>());
    // The server itself goes on.
    await files.UploadAsync("more", blobs["more"] = Bytes(100, 1));
    await Assert.ThrowsAsync<IOException>(() => host.Storage.Backups.CreateAsync());
    await vault.StartAgainAsync();
    location = Locate();
    await host.StopAsync();
    await using var again = await StartAsync();
    var completed = await again.Storage.Backups.CreateAsync("done");
    Assert.That(completed.SentBytes, Is.LessThan(completed.Size - 5L * MiB));
    await CheckAsync("done", blobs);
  }

  [Test]
  public async Task OnlyOneStorageUsesALocation()
  {
    await using (var host = await StartAsync())
    {
      var files = await host.Storage.CreateContainerAsync("files");
      await files.UploadAsync("a", Bytes(MiB, 1));
      await host.Storage.Backups.CreateAsync("first");
    }
    // A restored storage is another one, though it has the same contents.
    var restored = Path.Combine(root.FullName, "restored");
    await location.RestoreAsync("first", restored, Settings());
    await using var copy = await StartAsync(path: restored);
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => copy.Storage.Backups.CreateAsync());
    Assert.That(error.Message, Does.Contain("another storage"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => copy.Storage.Backups.DeleteAsync("first"));
    var taken = await copy.Storage.Backups.CreateAsync("second", takeOver: true);
    Assert.That(taken.SentBytes, Is.LessThan(100 * KiB), "It has the volumes it was restored from.");
    await using (var host = await StartAsync())
      await Assert.ThrowsAsync<InvalidOperationException>(() => host.Storage.Backups.CreateAsync());
    await CheckAsync("first", new() { ["a"] = Bytes(MiB, 1) });
    await CheckAsync("second", new() { ["a"] = Bytes(MiB, 1) });
  }

  [Test]
  public async Task ALocationWithOtherContentsOrWithoutItsBackupsIsRefused()
  {
    await using var host = await StartAsync();
    await host.Storage.CreateContainerAsync("files");
    await host.Storage.Backups.CreateAsync("first");
    // The share that had the backups is not mounted.
    if (remote)
      await vault.Storage.DeleteContainerAsync("main");
    else
      Directory.Delete(Path.Combine(Vault, "main"), true);
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Storage.Backups.CreateAsync());
    Assert.That(error.Message, Does.Contain("mounted"));
    await host.Storage.Backups.CreateAsync("anew", takeOver: true);
    await host.StopAsync();

    location = Locate("used");
    if (remote)
      await (await (await vault.ConnectAsAsync("bob", "bob-secret-0123456789")).CreateContainerAsync("used")).UploadAsync("records/mine", new byte[1]);
    else
    {
      Directory.CreateDirectory(Path.Combine(Vault, "used", "records"));
      File.WriteAllBytes(Path.Combine(Vault, "used", "records", "mine"), new byte[1]);
    }
    await using var other = await StartAsync();
    error = await Assert.ThrowsAsync<InvalidOperationException>(() => other.Storage.Backups.CreateAsync());
    Assert.That(error.Message, Does.Contain("other contents"));
    // Even if the operator insists, what is not of a backup stays.
    await other.Storage.Backups.CreateAsync("one", takeOver: true);
    await other.Storage.Backups.DeleteAsync("one");
    Assert.That(await ObjectsAsync(), Is.EqualTo(new[] { "records/mine" }));
  }

  [Test]
  public async Task DeletedAndExpiredBackupsGiveTheirSpaceBack()
  {
    await using var host = await StartAsync(new() { Location = location, KeepLast = 2 });
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("kept", Bytes(MiB, 1));
    await host.Storage.Backups.CreateAsync("named");
    var automatic = new List<string>();
    for (var i = 0; i < 4; ++i)
    {
      await files.UploadAsync("changing", Bytes(5 * MiB, i));
      automatic.Add((await host.Storage.Backups.CreateAsync()).Name);
    }
    Assert.That((await location.ListAsync()).Select(backup => backup.Name), Is.EquivalentTo(new[] { "named", automatic[2], automatic[3] }));
    foreach (var backup in await location.ListAsync())
      await location.VerifyAsync(backup.Name);
    await CheckAsync(automatic[2], new() { ["kept"] = Bytes(MiB, 1), ["changing"] = Bytes(5 * MiB, 2) });

    // Compaction moves what is left to a new volume, and the old ones go with the backups that need them.
    await Task.Delay(TestServer.TestLease * 1.1);
    await host.Storage.Maintenance.CompactVolumesAsync();
    await host.Storage.Backups.CreateAsync();
    await host.Storage.Backups.CreateAsync();
    var before = (await ObjectsAsync(BackupNames.Volumes)).Count;
    await host.Storage.Backups.DeleteAsync("named");
    Assert.That((await ObjectsAsync(BackupNames.Volumes)).Count, Is.LessThan(before));
    await Assert.ThrowsAsync<InvalidOperationException>(() => host.Storage.Backups.DeleteAsync("named"));
    var needed = new HashSet<string>();
    foreach (var backup in await location.ListAsync())
      await ChangeAsync(async target => needed.UnionWith((await BackupReader.LoadAsync(target, backup.Name, default)).Objects()));
    Assert.That((await ObjectsAsync()).Where(name => !name.StartsWith(BackupNames.Points)), Is.EquivalentTo(needed));
    await CheckAsync(null, new() { ["kept"] = Bytes(MiB, 1), ["changing"] = Bytes(5 * MiB, 3) });
  }

  [TestCase(BackupNames.Volumes)]
  [TestCase(BackupNames.Records)]
  public async Task DamageIsFoundAndSentAgain(string kind)
  {
    await using var host = await StartAsync();
    var files = await host.Storage.CreateContainerAsync("files");
    var content = Bytes(3 * MiB, 1);
    await files.UploadAsync("a", content);
    await host.Storage.Backups.CreateAsync("first");
    var name = (await ObjectsAsync(kind)).First();
    await ChangeAsync(async target =>
    {
      var bytes = await target.ReadAsync(name, default);
      bytes[bytes.Length / 2] ^= 1;
      await target.WriteAsync(name, bytes, default);
    });
    var error = await Assert.ThrowsAsync<InvalidDataException>(() => host.Storage.Backups.VerifyAsync());
    Assert.That(error.Message, Does.Contain(name));
    var target = Path.Combine(root.FullName, "restored");
    await Assert.ThrowsAsync<InvalidDataException>(() => location.RestoreAsync("first", target));
    Assert.That(Directory.EnumerateFileSystemEntries(root.FullName, "restored*"), Is.Empty);

    await Assert.ThrowsAsync<InvalidDataException>(() => host.Storage.Backups.VerifyAsync(removeDamaged: true));
    Assert.That(await ObjectsAsync(), Has.None.EqualTo(name));
    await host.Storage.Backups.CreateAsync("second");
    // The object that came back completes the earlier backup too.
    await host.Storage.Backups.VerifyAsync("first");
    await CheckAsync("second", new() { ["a"] = content });

    // A damaged description only costs its own backup, but nothing is reclaimed while no one knows what it needs.
    await ChangeAsync(target => target.WriteAsync(BackupNames.Point("first"), new byte[100], default));
    var backups = await location.ListAsync();
    Assert.That(backups.Single(backup => backup.IsDamaged).Name, Is.EqualTo("first"));
    await host.Storage.Backups.VerifyAsync();
    await Assert.ThrowsAsync<InvalidDataException>(() => host.Storage.Backups.VerifyAsync("first"));
    await host.Storage.Backups.CreateAsync("third");
    error = await Assert.ThrowsAsync<InvalidDataException>(() => host.Storage.Backups.DeleteAsync("second"));
    Assert.That(error.Message, Does.Contain("'second' is deleted").And.Contain("'first'"));
    Assert.That((await location.ListAsync()).Select(backup => backup.Name), Is.EquivalentTo(["first", "third"]));
    await host.Storage.Backups.DeleteAsync("first");
    await CheckAsync(null, new() { ["a"] = content });
  }

  [Test]
  public async Task RemovingDamageWaitsForTheBackupUnderWay()
  {
    await using var host = await StartAsync(new() { Location = location, MaximumBytesPerSecond = MiB });
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(100 * KiB, 1));
    await host.Storage.Backups.CreateAsync("first");
    var before = (await ObjectsAsync()).Count();
    await files.UploadAsync("b", Bytes(3 * MiB, 2));
    var backup = host.Storage.Backups.CreateAsync("second");
    while ((await ObjectsAsync()).Count() == before)
      await Task.Delay(10);
    Assert.That(backup.IsCompleted, Is.False);
    await host.Storage.Backups.VerifyAsync("first", removeDamaged: true).WaitAsync(Timeout);
    // The reply to the backup can come a moment after the one to the check that waited for it.
    Assert.That((await location.ListAsync()).Select(found => found.Name), Does.Contain("second"));
    await backup.WaitAsync(Timeout);
  }

  [Test]
  public async Task AFailureToReadIsNoDamage()
  {
    if (remote)
      Assert.Ignore("A server tells the two apart itself.");
    await using var host = await StartAsync();
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(MiB, 1));
    await host.Storage.Backups.CreateAsync("first");
    var name = (await ObjectsAsync(BackupNames.Volumes)).First();
    var path = Path.Combine(Vault, "main", name);
    File.Move(path, path + ".aside");
    File.CreateSymbolicLink(path, path);
    var error = await Assert.ThrowsAsync<IOException>(() => location.VerifyAsync());
    Assert.That(error, Is.Not.InstanceOf<InvalidDataException>());
    await Assert.ThatAsync(() => host.Storage.Backups.VerifyAsync(removeDamaged: true), Throws.Exception);
    Assert.That(new FileInfo(path).LinkTarget, Is.EqualTo(path), "It must not be deleted.");
    File.Delete(path);
    File.Move(path + ".aside", path);
    await host.Storage.Backups.VerifyAsync();
  }

  [Test]
  public async Task TheScheduleRunsAcrossRestartsAndFailures()
  {
    await using var host = await StartAsync(new() { Location = location, Interval = TimeSpan.FromSeconds(1), KeepLast = 3 });
    await (await host.Storage.CreateContainerAsync("files")).UploadAsync("a", Bytes(100, 1));
    // Unlike the location, the server can list its backups before the first one.
    await TestServer.WaitUntilAsync(async () => (await host.Storage.Backups.ListAsync()).Count == 3);
    var newest = (await location.ListAsync())[0].CreatedAt;
    await TestServer.WaitUntilAsync(async () => (await location.ListAsync())[0].CreatedAt > newest);
    Assert.That(await location.ListAsync(), Has.Count.LessThanOrEqualTo(4));
    await host.StopAsync();
    var last = (await location.ListAsync())[0].CreatedAt;

    // One that is not due yet waits, although the server has just started.
    await using var hourly = await StartAsync(new() { Location = location, Interval = TimeSpan.FromHours(1) });
    await Task.Delay(500);
    Assert.That((await location.ListAsync())[0].CreatedAt, Is.EqualTo(last));
    await hourly.StopAsync();
    // One that was due while the server was down runs at once.
    await Task.Delay(1000);
    await using var overdue = await StartAsync(new() { Location = location, Interval = TimeSpan.FromSeconds(1.2) });
    await TestServer.WaitUntilAsync(async () => (await location.ListAsync())[0].CreatedAt > last);
  }

  [Test]
  public async Task AVolumeThatTakesANumberAgainIsAnotherOne()
  {
    // What a power loss does that undoes the record of a volume but not the backup of its bytes.
    await using var host = await StartAsync();
    var files = await host.Storage.CreateContainerAsync("files");
    await host.StopAsync();
    var before = Path.Combine(root.FullName, "before");
    Copy(Source, before);
    await host.StartAgainAsync();
    files = await host.Storage.GetContainerAsync("files");
    await files.UploadAsync("lost", Bytes(2 * MiB, 1));
    await host.Storage.Backups.CreateAsync("lost");
    await host.StopAsync();
    Directory.Delete(Source, true);
    Copy(before, Source);
    await host.StartAgainAsync();
    files = await host.Storage.GetContainerAsync("files");
    await files.UploadAsync("new", Bytes(2 * MiB, 2));
    location = Locate();
    await host.Storage.Backups.CreateAsync("new");
    await CheckAsync("lost", new() { ["lost"] = Bytes(2 * MiB, 1) });
    await CheckAsync("new", new() { ["new"] = Bytes(2 * MiB, 2) });
  }

  static void Copy(string from, string to)
  {
    Directory.CreateDirectory(to, File.GetUnixFileMode(from));
    foreach (var file in Directory.EnumerateFiles(from))
      File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    foreach (var directory in Directory.EnumerateDirectories(from))
      Copy(directory, Path.Combine(to, Path.GetFileName(directory)));
  }
}
