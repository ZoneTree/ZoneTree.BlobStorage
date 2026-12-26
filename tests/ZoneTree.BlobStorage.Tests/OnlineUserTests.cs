using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server.Daemon;

namespace ZoneTree.BlobStorage.Server.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class OnlineUserTests
{
  DirectoryInfo root;
  string Storage => Path.Combine(root.FullName, "storage");
  ZoneTreeBlobServer server;
  ZoneTreeBlobClient admin;
  const string Secret = "owner-secret";

  [SetUp]
  public async Task SetUp()
  {
    root = Directory.CreateTempSubdirectory("accounts-");
    await ZoneTreeBlobServer.InitializeAsync(Storage, ZoneTreeBlobUser.Create("owner", Secret, isAdmin: true));
    await StartAsync();
  }

  async Task StartAsync()
  {
    server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Storage, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)]
    });
    admin = await Connect("owner", Secret);
  }

  async Task RestartAsync()
  {
    await admin.DisposeAsync();
    await server.DisposeAsync();
    await StartAsync();
  }

  [TearDown]
  public async Task TearDown()
  {
    await admin.DisposeAsync();
    await server.DisposeAsync();
    root.Delete(true);
  }

  Task<ZoneTreeBlobClient> Connect(string name, string password) => ZoneTreeBlobClient.ConnectAsync(new()
  {
    UserName = name, Password = password, Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
  }).AsTask();

  [Test]
  public async Task OnlyAdminsManageUsersAndGrantsTakeEffectOnExistingConnections()
  {
    IBlobUserManagement users = admin;
    await users.CreateUserAsync("reader", "first");
    await Assert.ThrowsAsync<InvalidOperationException>(() => server.CreateUserAsync("reader", "another"));
    await using var reader = await Connect("reader", "first");
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.GetUsersAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.CreateUserAsync("another", "pass"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ChangePasswordAsync("owner", "pass"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.DisableUserAsync("owner"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.SetPermissionsAsync("reader", new() { IsAdmin = true }));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.CreateContainerAsync("docs"));
    await server.SetPermissionsAsync("reader", new() { CanCreate = true });
    await reader.CreateContainerAsync("docs");
    await users.SetPermissionsAsync("reader", new() { IsAdmin = true });
    Assert.That(await reader.GetUsersAsync(), Is.EqualTo(new[]
    {
      new BlobUserInfo("owner", true, false, false), new BlobUserInfo("reader", true, false, false)
    }));
    await reader.SetPermissionsAsync("reader", new());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.GetUsersAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.CreateContainerAsync("other"));
    await reader.GetContainerAsync("docs");
  }

  [Test]
  public async Task RotationAndDisableRevokeAllSessionsAndSurviveRestart()
  {
    await server.CreateUserAsync("writer", "original", new() { CanCreate = true });
    await using var first = await Connect("writer", "original");
    await using var second = await Connect("writer", "original");
    await admin.ChangePasswordAsync("writer", "next");
    await TestServer.WaitUntilAsync(() => server.ConnectionCount == 1);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connect("writer", "original"));
    await using var third = await Connect("writer", "next");
    await server.DisconnectUserAsync("writer");
    await TestServer.WaitUntilAsync(() => server.ConnectionCount == 1);
    await using var fourth = await Connect("writer", "next");
    await admin.DisableUserAsync("writer");
    await TestServer.WaitUntilAsync(() => server.ConnectionCount == 1);
    await server.ChangePasswordAsync("writer", "final");
    await RestartAsync();
    Assert.That((await server.GetUsersAsync()).Single(u => u.Name == "writer"),
        Is.EqualTo(new BlobUserInfo("writer", false, true, true)));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connect("writer", "final"));
    await admin.EnableUserAsync("writer");
    await using var writer = await Connect("writer", "final");
    await writer.CreateContainerAsync("after-restart");
  }

  [Test]
  public async Task OwnPasswordChangeAcknowledgesBeforeDisconnect()
  {
    await admin.ChangePasswordAsync("owner", "changed");
    await TestServer.WaitUntilAsync(() => server.ConnectionCount == 0);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connect("owner", Secret));
    await using var replacement = await Connect("owner", "changed");
    await replacement.GetUsersAsync();
  }

  [Test]
  public async Task ReusingADeletedNameNeverRestoresOldContainerGrants()
  {
    await admin.CreateUserAsync("alice", "old", new() { CanCreate = true });
    await using var alice = await Connect("alice", "old");
    await alice.CreateContainerAsync("private");
    await admin.CreateContainerAsync("shared", new()
    {
      Permissions = new() { Principals = new Dictionary<string, BlobPermissions>
      {
        ["alice"] = BlobPermissions.All, ["Alice"] = BlobPermissions.Read
      } }
    });
    await admin.DeleteUserAsync("alice");
    await TestServer.WaitUntilAsync(() => server.ConnectionCount == 1);
    await RestartAsync();
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connect("alice", "old"));
    await server.CreateUserAsync("alice", "new");
    await using var replacement = await Connect("alice", "new");
    Assert.That(await replacement.GetContainerNamesAsync(), Is.Empty);
    var grants = await admin.GetContainerPermissionsAsync("shared");
    Assert.That(grants.Principals.Keys, Is.EqualTo(new[] { "Alice" }));
  }

  [Test]
  public async Task ConcurrentRemovalsCannotLeaveTheStoreWithoutAnEnabledAdmin()
  {
    await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DisableUserAsync("owner"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => server.DeleteUserAsync("owner"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => admin.SetPermissionsAsync("owner", new()));
    await admin.CreateUserAsync("other", "secret", new() { IsAdmin = true });
    var attempts = new[] { server.DisableUserAsync("owner"), server.DeleteUserAsync("other") };
    await Assert.ThrowsAsync<InvalidOperationException>(() => Task.WhenAll(attempts));
    Assert.That(attempts.Count(t => t.IsCompletedSuccessfully), Is.EqualTo(1));
    Assert.That((await server.GetUsersAsync()).Count(u => u.IsAdmin && !u.IsDisabled), Is.EqualTo(1));
  }

  [Test]
  public async Task RevokedOrSupersededSessionsCannotRegainAdministrativeAccess()
  {
    var old = ZoneTreeBlobUser.Create("owner", Secret, isAdmin: true);
    var next = ZoneTreeBlobUser.Create("owner", "new", isAdmin: true);
    await using var stale = new BlobSession(old, 1);
    var accounts = new BlobUsers(server.Database, [next], persist: false, new());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => accounts.ListAsync(stale, default));
    stale.Revoke();
    Assert.That(stale.TryUpdate(old, next), Is.False);
    Assert.Throws<UnauthorizedAccessException>(() => _ = stale.Admin);
  }

  [Test]
  public async Task OnlineCliKeepsTargetPasswordSeparateAndRequiresExplicitGrants()
  {
    var port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
    File.WriteAllText(Path.Combine(root.FullName, "ztblobd.json"), $"{{\"Port\":{port}}}");
    var newPassword = Path.Combine(root.FullName, "new-password");
    File.WriteAllText(newPassword, "separate-password\n");
    File.SetUnixFileMode(newPassword, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    Task<int> Run(params string[] args) => Cli.RunAsync(["user", .. args, "--data", root.FullName, "--admin", "owner"],
        key => key == "ZTBLOBD_ADMIN_PASSWORD" ? Secret : null, default);
    Assert.That(await Run("create", "worker", "--password-file", newPassword, "--create-containers"), Is.Zero);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connect("worker", Secret));
    await using var worker = await Connect("worker", "separate-password");
    Assert.That(await Run("permissions", "worker", "--administrator"), Is.EqualTo(2));
    Assert.That(await Run("permissions", "worker", "--administrator", "--create-containers"), Is.EqualTo(2));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => worker.GetUsersAsync());
    await worker.CreateContainerAsync("docs");
    Assert.That(await Run("permissions", "worker", "--administrator", "--create-containers=false", "--back-up=false"), Is.Zero);
    await worker.GetUsersAsync();
    Assert.That(await Run("disable", "worker"), Is.Zero);
    await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DisableUserAsync("owner"));
  }

  [Test]
  public async Task TheGrantToBackUpIsKeptAndListed()
  {
    await admin.CreateUserAsync("keeper", Secret, new() { CanBackUp = true });
    async Task<BlobUserInfo> Read() => (await admin.GetUsersAsync()).Single(user => user.Name == "keeper");
    Assert.That(await Read(), Is.EqualTo(new BlobUserInfo("keeper", false, false, false) { CanBackUp = true }));
    // Other changes of the account leave it.
    await admin.ChangePasswordAsync("keeper", Secret + "2");
    await admin.DisableUserAsync("keeper");
    await admin.EnableUserAsync("keeper");
    Assert.That((await Read()).CanBackUp, Is.True);
    await server.DisposeAsync();
    using (var metadata = await BlobMetadata.OpenAsync(Path.Combine(root.FullName, "storage"), requireExisting: true))
    {
      Assert.That(metadata.ReadUsers().Single(user => user.Name == "keeper").CanBackUp, Is.True);
      await BlobUsers.ResetOfflineAsync(metadata, "keeper", Secret, null);
      Assert.That(metadata.ReadUsers().Single(user => user.Name == "keeper").CanBackUp, Is.True);
      await BlobUsers.ResetOfflineAsync(metadata, "keeper", Secret, null, canBackUp: false);
      Assert.That(metadata.ReadUsers().Single(user => user.Name == "keeper").CanBackUp, Is.False);
    }
  }

  [Test]
  public async Task TemporaryUsersStayInMemoryAndOfflineRecoveryRequiresAnAdministrator()
  {
    var path = Path.Combine(root.FullName, "other");
    var data = Path.Combine(path, "storage");
    await using (var temporary = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = data, EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
      Users = [ZoneTreeBlobUser.Create("temp", Secret, isAdmin: true)]
    }))
    {
      await temporary.CreateUserAsync("guest", "secret");
      Assert.That(await temporary.GetUsersAsync(), Has.Count.EqualTo(2));
    }
    var result = await Cli.RunAsync(["user", "--data", path, "--user", "guest"],
        key => key == "ZTBLOBD_ADMIN_PASSWORD" ? Secret : null, default);
    Assert.That(result, Is.Not.Zero);
    await ZoneTreeBlobServer.InitializeAsync(data, ZoneTreeBlobUser.Create("admin", Secret, isAdmin: true));
    using var metadata = await BlobMetadata.OpenAsync(data, true);
    Assert.That(metadata.ReadUsers().Single().Name, Is.EqualTo("admin"));
  }
}
