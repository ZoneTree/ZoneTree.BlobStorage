using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server.Tests;

internal sealed class TestServer(ZoneTreeBlobServerOptions options, string user) : IAsyncDisposable
{
  internal static readonly TimeSpan TestLease = TimeSpan.FromSeconds(1);
  internal TimeSpan Lease => options.Storage.DownloadLease;
  internal ZoneTreeBlobServer Server { get; private set; }
  internal BlobDatabase Database => Server.Database;
  internal ZoneTreeBlobClient Storage { get; private set; }

  internal static async Task<TestServer> StartAsync(string path, BlobStorageOptions settings = null, int maxUploads = 128, string user = "ops",
      int maxHandlers = ZoneTreeBlobServerOptions.DefaultMaxConcurrentHandlers, IZoneTreeLogger logger = null)
  {
    var host = new TestServer(new ZoneTreeBlobServerOptions
    {
      DataDirectory = path,
      Logger = logger ?? new ConsoleLogger(),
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
    await Server.DisposeAsync();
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
