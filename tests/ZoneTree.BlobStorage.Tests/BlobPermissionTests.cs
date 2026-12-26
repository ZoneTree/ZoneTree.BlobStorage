using System.Buffers;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

[TestFixture]
[Parallelizable(ParallelScope.None)]
public sealed class BlobPermissionTests
{
  const string AliceSecret = "alice-secret-0123456789";
  const string BobSecret = "bob-secret-0123456789";
  const string CarolSecret = "carol-secret-0123456789";
  const string OpsSecret = "ops-secret-0123456789";

  string DataDirectory;

  [SetUp]
  public void SetUp() => DataDirectory = Directory.CreateTempSubdirectory("blob-test-").FullName;

  [TearDown]
  public void TearDown()
  {
    if (Directory.Exists(DataDirectory))
      Directory.Delete(DataDirectory, recursive: true);
  }

  Task<TestServer> StartAsync() => TestServer.StartAsync(DataDirectory, user: "alice");

  [Test]
  public async Task LoginRejectsWrongPasswordAndUnknownUser()
  {
    await using var host = await StartAsync();
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.ConnectAsAsync("alice", "wrong").AsTask());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.ConnectAsAsync("unknown", AliceSecret).AsTask());
    await using var bob = await host.ConnectAsAsync("bob", BobSecret);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bob.Backups.CreateAsync("denied"));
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

  static ObjectPermissions Grant(BlobPermissions everyone, params (string Principal, BlobPermissions Permissions)[] principals) => new()
  {
    Everyone = everyone,
    Principals = principals.ToDictionary(grant => grant.Principal, grant => grant.Permissions, StringComparer.Ordinal)
  };

  [Test]
  public async Task AContainerIsItsCreatorsAloneAndAnAdministratorsAsWell()
  {
    await using var host = await StartAsync();
    var alice = host.Storage;
    var files = await alice.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(1000, 1));
    var permissions = await alice.GetContainerPermissionsAsync("files");
    Assert.That((permissions.Everyone, permissions.Principals.Single()), Is.EqualTo((BlobPermissions.None, KeyValuePair.Create("alice", BlobPermissions.All))));

    await using var bobClient = await host.ConnectAsAsync("bob", BobSecret);
    var bob = bobClient;
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bob.GetContainerAsync("files"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bob.GetContainerPropertiesAsync("files"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bob.DeleteContainerAsync("files"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bob.GetOrCreateContainerAsync("files"));
    Assert.That(await bob.GetContainerNamesAsync(), Is.Empty);
    // The handle alice opened does not serve bob: each request goes by the principal that makes it.
    await bob.CreateContainerAsync("bobs");
    Assert.That(await bob.GetContainerNamesAsync(), Is.EqualTo(new[] { "bobs" }));

    await using var opsClient = await host.ConnectAsAsync("ops", OpsSecret);
    var ops = opsClient;
    Assert.That(await ops.GetContainerNamesAsync(), Is.EqualTo(new[] { "bobs", "files" }));
    Assert.That(await ReadAsync(await ops.GetContainerAsync("files"), "a"), Is.EqualTo(Bytes(1000, 1)));
    await ops.SetContainerPermissionsAsync("files", Grant(BlobPermissions.None, ("bob", BlobPermissions.Read)));
    Assert.That(await ReadAsync(await bob.GetContainerAsync("files"), "a"), Is.EqualTo(Bytes(1000, 1)));
    // The permissions alice's container now names leave her out: an administrator gave it to bob.
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await files.UploadAsync("b", Bytes(10, 2)));
    Assert.That(await ops.DeleteContainerAsync("files"), Is.True);
  }

  [Test]
  public async Task EachPrincipalMayDoWhatItsPermissionsAndEveryonesSay()
  {
    await using var host = await StartAsync();
    var shared = await host.Storage.CreateContainerAsync("shared", new BlobContainerOptions
    {
      Permissions = Grant(BlobPermissions.Read, ("alice", BlobPermissions.All), ("bob", BlobPermissions.Write))
    });
    await shared.UploadAsync("a", Bytes(1000, 1));

    // Bob reads, as everyone does, and writes.
    await using var bobClient = await host.ConnectAsAsync("bob", BobSecret);
    var bobs = await bobClient.GetContainerAsync("shared");
    await bobs.UploadAsync("b", Bytes(1000, 2));
    Assert.That(await ReadAsync(bobs, "a"), Is.EqualTo(Bytes(1000, 1)));
    await bobs.RenameAsync("b", "c");
    await bobs.DeleteAsync("c");
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        await bobClient.SetContainerQuotaAsync("shared", new BlobContainerQuota { MaximumBlobs = 1 }));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        await bobClient.SetContainerRetentionAsync("shared", new BlobContainerRetention { MaximumVersions = 0 }));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bobClient.GetContainerPermissionsAsync("shared"));

    // Carol only reads.
    await using var carolClient = await host.ConnectAsAsync("carol", CarolSecret);
    var carols = await carolClient.GetContainerAsync("shared");
    Assert.That(await ReadAsync(carols, "a"), Is.EqualTo(Bytes(1000, 1)));
    Assert.That((await carols.ListAsync()).Blobs.Select(blob => blob.Name), Is.EqualTo(new[] { "a" }));
    Assert.That((await carols.GetStatisticsAsync()).Blobs, Is.EqualTo(1));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carols.UploadAsync("d", Bytes(10, 3)));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carols.DeleteAsync("a"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carols.AppendAsync("log", Bytes(10, 4)));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carols.StageAsync(Bytes(10, 5)));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carols.BeginUploadAsync("big"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carols.CopyAsync("a", "copy"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await carolClient.DeleteContainerAsync("shared"));
  }

  [Test]
  public async Task APrincipalThatOnlyWritesNeitherReadsNorLists()
  {
    await using var host = await StartAsync();
    var drop = await host.Storage.CreateContainerAsync("drop", new BlobContainerOptions
    {
      Permissions = Grant(BlobPermissions.None, ("alice", BlobPermissions.All), ("bob", BlobPermissions.Write))
    });
    await using var bobClient = await host.ConnectAsAsync("bob", BobSecret);
    var bobs = await bobClient.GetContainerAsync("drop");
    await bobs.UploadAsync("report", Bytes(1000, 1));
    // The server checks permissions on each part of a large upload.
    await bobs.UploadAsync("large", Bytes(9 * 1024 * 1024, 2));
    await bobs.AppendAsync("log", Bytes(100, 3));

    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await ReadAsync(bobs, "report"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bobs.GetPropertiesAsync("report"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bobs.ListAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await bobs.CopyAsync("report", "copy"));
    Assert.That(await ReadAsync(drop, "large"), Is.EqualTo(Bytes(9 * 1024 * 1024, 2)));
  }

  [Test]
  public async Task AChangeOfPermissionsHoldsAtOnceForAContainerOpenedBefore()
  {
    await using var host = await StartAsync();
    var storage = host.Storage;
    var files = await storage.CreateContainerAsync("files");
    await files.UploadAsync("a", Bytes(1000, 1));
    await storage.SetContainerPermissionsAsync("files",
        Grant(BlobPermissions.None, ("alice", BlobPermissions.All), ("bob", BlobPermissions.Read | BlobPermissions.Write)));

    await using var bobClient = await host.ConnectAsAsync("bob", BobSecret);
    var bobs = await bobClient.GetContainerAsync("files");
    Assert.That(await ReadAsync(bobs, "a"), Is.EqualTo(Bytes(1000, 1)));
    var upload = await bobs.BeginUploadAsync("big");
    await upload.UploadPartAsync(1, Bytes(1000, 2));
    await storage.SetContainerPermissionsAsync("files", ObjectPermissions.Private("alice"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await ReadAsync(bobs, "a"));
    // An upload bob began goes by the permissions as they are now: its next part and its completion are refused.
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await upload.UploadPartAsync(2, Bytes(1000, 3)));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await upload.UploadPartAsync(2, Bytes(5 * 1024 * 1024, 4)));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await upload.CompleteAsync());

    await host.RestartAsync();
    await using var again = await host.ConnectAsAsync("bob", BobSecret);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await again.GetContainerAsync("files"));
    await Assert.ThrowsAsync<ArgumentException>(async () =>
        await storage.SetContainerPermissionsAsync("files", Grant(BlobPermissions.None, (" ", BlobPermissions.Read))));
    await Assert.ThrowsAsync<ArgumentException>(async () =>
        await storage.SetContainerPermissionsAsync("files", Grant((BlobPermissions)8)));
  }

  [Test]
  public async Task CopiesNeedToReadTheirSource()
  {
    await using var host = await StartAsync();
    var sources = await host.Storage.CreateContainerAsync("sources");
    await sources.UploadAsync("a", Bytes(10_000, 1));

    await using var bobClient = await host.ConnectAsAsync("bob", BobSecret);
    var bobs = await bobClient.CreateContainerAsync("bobs");
    await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        await bobs.CopyAsync("a", "copy", new BlobCopyOptions { SourceContainer = "sources" }));
    await host.Storage.SetContainerPermissionsAsync("sources", Grant(BlobPermissions.Read, ("alice", BlobPermissions.All)));
    await bobs.CopyAsync("a", "copy", new BlobCopyOptions { SourceContainer = "sources" });
    Assert.That(await ReadAsync(bobs, "copy"), Is.EqualTo(Bytes(10_000, 1)));
  }
}
