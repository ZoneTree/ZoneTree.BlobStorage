using System.Net;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class EmbeddedUsersTests
{
  DirectoryInfo root;
  string Storage => Path.Combine(root.FullName, "storage");

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("embedded-");

  [TearDown]
  public void Delete() => root.Delete(true);

  static ValueTask<ZoneTreeBlobClient> ConnectAsync(ZoneTreeBlobServer server, string name, string password)
      => ZoneTreeBlobClient.ConnectAsync(new()
      {
        Port = ((IPEndPoint)server.LocalEndPoints[0]).Port,
        UserName = name,
        Password = password
      });

  [Test]
  public async Task InitializationRequiresAnAdministratorAndExclusiveAccessAndNeverReplacesAccounts()
  {
    var admin = ZoneTreeBlobUser.Create("owner", "original-password", isAdmin: true);
    await Assert.ThrowsAsync<ArgumentException>(() =>
        ZoneTreeBlobServer.InitializeAsync(Storage, ZoneTreeBlobUser.Create("reader", "reader-password")));
    await Assert.ThrowsAsync<OperationCanceledException>(() =>
        ZoneTreeBlobServer.InitializeAsync(Storage, admin, new CancellationToken(true)));
    Assert.That(Directory.Exists(Storage), Is.False);

    await ZoneTreeBlobServer.InitializeAsync(Storage, admin);
    var replacement = ZoneTreeBlobUser.Create("owner", "replacement-password", isAdmin: true);
    await Assert.ThrowsAsync<InvalidOperationException>(() => ZoneTreeBlobServer.InitializeAsync(Storage, replacement));
    await Assert.ThrowsAsync<ArgumentException>(() => ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Storage, Users = []
    }).AsTask());
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Storage, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)]
    });
    await Assert.ThrowsAsync<IOException>(() => ZoneTreeBlobServer.InitializeAsync(Storage, replacement));
    await using var owner = await ConnectAsync(server, "owner", "original-password");
    await owner.CreateContainerAsync("docs");
  }

  [Test]
  public async Task SuppliedAccountsReplaceStoredLoginsForOneRunOnly()
  {
    await ZoneTreeBlobServer.InitializeAsync(Storage, ZoneTreeBlobUser.Create("owner", "owner-password", isAdmin: true));
    await using (var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Storage, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      Users = [ZoneTreeBlobUser.Create("temporary", "temporary-password")]
    }))
    {
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ConnectAsync(server, "owner", "owner-password").AsTask());
      await using var guest = await ConnectAsync(server, "temporary", "temporary-password");
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.Backups.CreateAsync("denied"));
    }

    await using var reopened = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Storage, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)], Users = null
    });
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ConnectAsync(reopened, "temporary", "temporary-password").AsTask());
    await using var owner = await ConnectAsync(reopened, "owner", "owner-password");
    await owner.CreateContainerAsync("docs");
  }

  [Test]
  public async Task RestoredStoreNeedsAFreshAdministratorAndRetainsBlobs()
  {
    await ZoneTreeBlobServer.InitializeAsync(Storage, ZoneTreeBlobUser.Create("owner", "owner-password", isAdmin: true));
    await using (var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Storage, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)]
    }))
    {
      await using var owner = await ConnectAsync(server, "owner", "owner-password");
      var docs = await owner.CreateContainerAsync("docs");
      await docs.UploadAsync("sample", "hello"u8.ToArray());
      await owner.Backups.CreateAsync("safe");
    }

    var copy = Path.Combine(root.FullName, "copy");
    await BlobBackupLocation.InDirectory(Path.Combine(Storage, "backups")).RestoreAsync("safe", copy);
    var options = new ZoneTreeBlobServerOptions { DataDirectory = copy, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)] };
    await Assert.ThrowsAsync<InvalidDataException>(() => ZoneTreeBlobServer.StartAsync(options).AsTask());
    await ZoneTreeBlobServer.InitializeAsync(copy, ZoneTreeBlobUser.Create("new-owner", "new-password", isAdmin: true));
    await using var restored = await ZoneTreeBlobServer.StartAsync(options);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ConnectAsync(restored, "owner", "owner-password").AsTask());
    await using var admin = await ConnectAsync(restored, "new-owner", "new-password");
    var files = await admin.GetContainerAsync("docs");
    Assert.That((await files.GetPropertiesAsync("sample")).Size, Is.EqualTo(5));
  }
}
