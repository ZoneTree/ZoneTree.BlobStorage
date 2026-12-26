using System.Net;
using System.Net.Sockets;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class DrainTests
{
  DirectoryInfo root;
  static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("drain-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task OnlyAnAdministratorCanDrainAndIdleConnectionsCloseImmediately()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    await using var alice = await host.ConnectAsAsync("alice", "alice-secret-0123456789");
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await alice.DrainAsync());
    await alice.SyncWalAsync();
    Assert.Throws<ArgumentOutOfRangeException>(() => { host.Server.DrainAsync(TimeSpan.FromTicks(-1)); });
    Assert.That(await host.Storage.DrainAsync().WaitAsync(Limit), Is.Zero);
    Assert.That(await host.Server.Drained.WaitAsync(Limit), Is.Zero);
    Assert.That(host.Server.ConnectionCount, Is.Zero);
  }

  [Test]
  public async Task LeasedDownloadCanFinishAndReleaseAfterDrainStarts()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var port = ((IPEndPoint)host.Server.LocalEndPoints.Single()).Port;
    var files = await host.Storage.CreateContainerAsync("files");
    var bytes = new byte[5 * 1024 * 1024];
    new Random(42).NextBytes(bytes);
    await files.UploadAsync("large", bytes);
    await using var download = await files.DownloadAsync("large");
    var drain = host.Server.DrainAsync(Limit);
    Assert.That(host.Server.DrainAsync(TimeSpan.Zero), Is.SameAs(drain));
    await Task.Delay(100);
    Assert.That(drain.IsCompleted, Is.False);
    using var tcp = new TcpClient();
    await Assert.ThrowsAsync<SocketException>(async () => await tcp.ConnectAsync(IPAddress.Loopback, port));
    await Assert.ThrowsAsync<IOException>(async () => await host.Storage.SyncWalAsync());
    var result = new byte[bytes.Length];
    await download.Content.ReadExactlyAsync(result);
    await download.DisposeAsync();
    Assert.That(await drain.WaitAsync(Limit), Is.Zero);
    Assert.That(result.AsSpan().SequenceEqual(bytes));
  }

  [Test]
  public async Task TimeoutCountsBusyConnectionsAndStillAnswersTheAdministrator()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("large", new byte[1024 * 1024]);
    await using var download = await files.DownloadAsync("large");
    Assert.That(await host.Storage.DrainAsync(TimeSpan.Zero).WaitAsync(Limit), Is.EqualTo(1));
    Assert.That(await host.Server.Drained.WaitAsync(Limit), Is.EqualTo(1));
  }

  [Test]
  public async Task ServerDefaultInterruptsOnlyBusyPeersWhenTheAdministratorDisconnects()
  {
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.FullName, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      DrainTimeout = TimeSpan.FromMilliseconds(400), Users = [ZoneTreeBlobUser.Create("admin", "secret", true)]
    });
    ZoneTreeBlobClientOptions options = new()
    {
      UserName = "admin", Password = "secret", Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
    };
    await using var client = await ZoneTreeBlobClient.ConnectAsync(options);
    await using var admin = await ZoneTreeBlobClient.ConnectAsync(options);
    await using var idle = await ZoneTreeBlobClient.ConnectAsync(options);
    var files = await client.CreateContainerAsync("files");
    await files.UploadAsync("large", new byte[1024 * 1024]);
    await using var download = await files.DownloadAsync("large");
    using var stop = new CancellationTokenSource();
    var drain = admin.DrainAsync(cancellationToken: stop.Token);
    await TestServer.WaitUntilAsync(async () =>
    {
      try { await idle.SyncWalAsync(); return false; }
      catch (IOException) { return true; }
    }).WaitAsync(Limit);
    Assert.That(server.Drained.IsCompleted, Is.False);
    await stop.CancelAsync();
    await Assert.CatchAsync<OperationCanceledException>(async () => await drain);
    await admin.DisposeAsync();
    Assert.That(await server.Drained.WaitAsync(Limit), Is.EqualTo(1));
  }

  [Test]
  public async Task ControlLaneDrainWaitsForAnInFlightWriteAndItsReply()
  {
    await using var host = await TestServer.StartAsync(root.FullName, maxHandlers: 1);
    var files = await host.Storage.CreateContainerAsync("files");
    var core = host.Store("files").Core;
    await files.UploadAsync("source", new byte[524288]);
    Task copy;
    Task<int> drain;
    using (await core.Records.LockAsync(BlobKeys.OfBlob("copy")))
    {
      copy = files.CopyAsync("source", "copy");
      await TestServer.WaitUntilAsync(() => core.Leases.Count == 1).WaitAsync(Limit);
      drain = host.Storage.DrainAsync(Limit);
      await Task.Delay(80);
      Assert.That(drain.IsCompleted, Is.False);
    }
    await copy.WaitAsync(Limit);
    Assert.That(await drain.WaitAsync(Limit), Is.Zero);
    await host.Server.Drained.WaitAsync(Limit);
    await host.RestartAsync();
    Assert.That((await (await host.Storage.GetContainerAsync("files")).GetPropertiesAsync("copy")).Size, Is.EqualTo(524288));
  }
}
