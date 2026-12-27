using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server.Tests;

internal sealed class TestServer(ZoneTreeBlobServerOptions options, string user) : IAsyncDisposable
{
  internal static readonly TimeSpan TestLease = TimeSpan.FromSeconds(1);
  internal TimeSpan Lease => options.Storage.DownloadLease;
  ZoneTreeBlobServer stopped;
  /// <summary>
  /// Whether a stop drops the saved totals, so the next start counts the records as it does after a crash; for a test
  /// that writes records behind the server's back.
  /// </summary>
  internal bool DropsTotals { get; set; }
  /// <summary>
  /// Whether the saved totals may hold more bytes than the records, as they do once a record that was counted is
  /// damaged; never fewer, which would let compaction delete bytes in use.
  /// </summary>
  internal bool DamagesRecords { get; set; }
  internal ZoneTreeBlobServer Server { get; private set; }
  internal BlobDatabase Database => Server.Database;
  internal ZoneTreeBlobClient Storage { get; private set; }

  internal static async Task<TestServer> StartAsync(string path, BlobStorageOptions settings = null, int maxUploads = 128, string user = "ops",
      int maxHandlers = ZoneTreeBlobServerOptions.DefaultMaxConcurrentHandlers, IZoneTreeLogger logger = null, BlobBackupOptions backup = null,
      IReadOnlyList<BlobBackupPull> pulls = null)
  {
    var host = new TestServer(new ZoneTreeBlobServerOptions
    {
      DataDirectory = path,
      Logger = logger ?? new ConsoleLogger(),
      Backup = backup ?? new(),
      Pulls = pulls ?? [],
      EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      Storage = settings ?? new BlobStorageOptions { CompactionInterval = TimeSpan.FromHours(1), DownloadLease = TestLease },
      MaxUploadsPerConnection = maxUploads,
      MaxConcurrentHandlers = maxHandlers,
      Users = new[] { "alice", "bob", "carol", "ops" }.Select(name =>
          ZoneTreeBlobUser.Create(name, name + "-secret-0123456789", isAdmin: name == "ops", canCreate: true)).ToArray()
    }, user);
    await host.StartAgainAsync();
    return host;
  }

  internal ValueTask<ZoneTreeBlobClient> ConnectAsAsync(string name, string password)
      => ZoneTreeBlobClient.ConnectAsync(new()
      {
        UserName = name,
        Password = password,
        Port = ((IPEndPoint)Server.LocalEndPoints[0]).Port
      });

  internal async Task StartAgainAsync()
  {
    Server = await ZoneTreeBlobServer.StartAsync(options);
    Storage = await ConnectAsAsync(user, user + "-secret-0123456789");
  }

  internal async Task StopAsync()
  {
    await Storage.DisposeAsync();
    if (stopped == Server)
      return;
    stopped = Server;
    await Server.DisposeAsync();
    await VerifyTotalsAsync();
  }

  /// <summary>
  /// Checks that the totals the shutdown saved are what the records add up to. Compaction deletes volumes by them, so
  /// every test that stops a server checks them for what it did.
  /// </summary>
  async Task VerifyTotalsAsync()
  {
    using var metadata = await BlobMetadata.OpenAsync(options.DataDirectory, requireExisting: true, options.Storage, options.Logger);
    if (DropsTotals)
    {
      await metadata.TakeTotalsAsync();
      return;
    }
    var containers = new List<ContainerRecord>();
    metadata.ReadContainers(containers.Add, _ => { }, _ => { });
    foreach (var container in containers)
    {
      if (!metadata.Tree.TryGet(BlobMetadata.TotalsKey(container.Id), out var bytes))
        continue;
      var records = new BlobRecords(metadata.Tree, container.Id, metadata.SyncAsync);
      // The next start finishes an intent that a test left, and counts the records then.
      using (var intents = records.CreateIterator())
      {
        intents.Seek(BlobKeys.EveryIntent.Lower);
        if (intents.Next() && BlobKeys.EveryIntent.Contains(intents.CurrentKey))
          continue;
      }
      var saved = BlobTotals.Decode(bytes);
      var counted = BlobTotals.Count(records);
      if (DamagesRecords)
      {
        Assert.That((saved.Used.Blobs, saved.Used.Versions), Is.EqualTo((counted.Used.Blobs, counted.Used.Versions)), container.Name);
        Assert.That(saved.Used.Bytes, Is.GreaterThanOrEqualTo(counted.Used.Bytes), container.Name);
        foreach (var volume in counted.Volumes)
          Assert.That(saved.Volumes.Single(other => other.Number == volume.Number).Live, Is.GreaterThanOrEqualTo(volume.Live), container.Name);
        continue;
      }
      Assert.That(saved.Used, Is.EqualTo(counted.Used), container.Name);
      Assert.That(saved.Volumes.Select(volume => (volume.Number, volume.Live)),
          Is.EquivalentTo(counted.Volumes.Select(volume => (volume.Number, volume.Live))), container.Name);
      // Blobs that went may have reached further into a volume than those that are left.
      foreach (var volume in counted.Volumes)
        Assert.That(saved.Volumes.Single(other => other.Number == volume.Number).Reached, Is.GreaterThanOrEqualTo(volume.Reached), container.Name);
      Assert.That(saved.Uploads.Where(upload => upload.Bytes != 0), Is.EquivalentTo(counted.Uploads.Where(upload => upload.Bytes != 0)), container.Name);
      // An upload that was aborted before its first part is an orphan of no parts.
      Assert.That(saved.Orphans.Where(writeId => HasParts(records, writeId)), Is.EquivalentTo(counted.Orphans), container.Name);
      Assert.That(saved.Damaged, Is.EquivalentTo(counted.Damaged), container.Name);
    }
  }

  static bool HasParts(BlobRecords records, Guid writeId)
  {
    var range = BlobKeys.PartsOf(writeId);
    using var parts = records.CreateIterator();
    parts.Seek(range.Lower);
    return parts.Next() && range.Contains(parts.CurrentKey);
  }

  internal async Task RestartAsync()
  {
    await StopAsync();
    await StartAgainAsync();
  }

  internal string ContainerDirectory(string name) => Database.Volumes.DirectoryOf(Database.Get(name).Id);
  internal BlobContainerStore Store(string name) => Database.Store(Database.Get(name).Id);
  internal Task RunRoundsAsync() => Database.RunRoundAsync(default);
  public async ValueTask DisposeAsync() => await StopAsync();

  /// <summary>
  /// Waits until the server has deleted the recovery copies of a container's small writes. It deletes them in the
  /// background, so a test that counts records must wait for that first.
  /// </summary>
  internal Task WaitForRecoveryCopiesAsync(string container)
      => WaitUntilAsync(() => CountRecoveryCopies(Store(container).Core.Records) == 0);

  internal static int CountRecoveryCopies(BlobRecords records)
  {
    using var cursor = records.CreateIterator();
    cursor.Seek(BlobKeys.EveryRecovery.Lower);
    var count = 0;
    while (cursor.Next() && BlobKeys.EveryRecovery.Contains(cursor.CurrentKey))
      ++count;
    return count;
  }

  /// <summary>Waits until a condition holds, for up to half a minute.</summary>
  internal static async Task WaitUntilAsync(Func<bool> condition, Func<string> describe = null)
      => await WaitUntilAsync(() => Task.FromResult(condition()), describe);

  /// <summary>Waits until a condition holds, for up to half a minute; a failure says what the description reads then.</summary>
  internal static async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string> describe = null)
  {
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (!await condition())
    {
      if (DateTime.UtcNow > deadline)
        Assert.Fail("The condition did not hold within half a minute. " + describe?.Invoke());
      await Task.Delay(50);
    }
  }

}
