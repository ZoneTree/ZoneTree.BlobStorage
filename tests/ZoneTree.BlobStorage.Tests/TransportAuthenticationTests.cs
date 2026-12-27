using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class TransportAuthenticationTests
{
  DirectoryInfo root;
  string Unix => Path.Combine(root.FullName, "u");
  static IPEndPoint Tcp => new(IPAddress.Loopback, 0);
  static int Port(ZoneTreeBlobServer server) => ((IPEndPoint)server.LocalEndPoints[0]).Port;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("auth-");

  [TearDown]
  public void Delete() => root.Delete(true);

  static ValueTask<ZoneTreeBlobClient> Login(ZoneTreeBlobServer server, X509Certificate2 ca,
      X509Certificate2 certificate, string user = "ada", string password = "secret") =>
      ZoneTreeBlobClient.ConnectAsync(new()
      {
        UserName = user, Password = password, Port = Port(server), TlsRootCertificate = ca,
        TlsClientCertificate = certificate
      });

  static async Task Refused(ValueTask<ZoneTreeBlobClient> attempt)
  {
    try
    {
      await using var unexpected = await attempt;
      Assert.Fail("Unexpected successful login.");
    }
    catch (Exception e) when (e is UnauthorizedAccessException or IOException or
        System.Security.Authentication.AuthenticationException or PureGate.Socket.Protocol.SocketProtocolException) { }
  }

  [TestCase(ZoneTreeBlobClientCertificateMode.VerifyCA)]
  [TestCase(ZoneTreeBlobClientCertificateMode.VerifyFull)]
  public async Task TlsEnforcesTrustIdentityAndPassword(ZoneTreeBlobClientCertificateMode mode)
  {
    using var ca = TestCertificates.Authority("CA");
    using var foreign = TestCertificates.Authority("foreign");
    using var rootCa = TestCertificates.Public(ca);
    using var tls = TestCertificates.Server(ca);
    using var valid = TestCertificates.Client(ca, "other", "ada");
    using var wrong = TestCertificates.Client(ca, "ada", "Ada");
    using var outsider = TestCertificates.Client(foreign, "ada");
    using var expired = TestCertificates.Expired(ca, "ada");
    await using var host = await ZoneTreeBlobServer.StartAsync(new()
    {
      EndPoints = [Tcp, new UnixDomainSocketEndPoint(Unix)], DataDirectory = root.FullName,
      Users = [ZoneTreeBlobUser.Create("ada", "secret", true), ZoneTreeBlobUser.CreateForCertificate("Ada")],
      TlsCertificate = tls, TlsClientCertificateMode = mode, TlsClientCertificateRoots = [rootCa]
    });
    await using var client = await Login(host, rootCa, valid);
    Assert.That(await client.GetUsersAsync(), Has.Count.EqualTo(2));
    await Refused(Login(host, rootCa, null));
    await Refused(Login(host, rootCa, outsider));
    await Refused(Login(host, rootCa, expired));
    await Refused(Login(host, rootCa, tls));
    await Refused(Login(host, rootCa, valid, password: "wrong"));
    await Refused(Login(host, rootCa, valid, password: null));
    await Refused(Login(host, foreign, valid));
    if (mode == ZoneTreeBlobClientCertificateMode.VerifyFull)
      await Refused(Login(host, rootCa, wrong));
    else
    {
      await using var other = await Login(host, rootCa, wrong);
      await Refused(Login(host, rootCa, wrong, "Ada", null));
    }
    await using var unix = await ZoneTreeBlobClient.ConnectAsync(new() { UnixSocket = Unix, UserName = "ada", Password = "secret" });
    await Refused(ZoneTreeBlobClient.ConnectAsync(new() { UnixSocket = Unix, UserName = "ada" }));
    await Refused(ZoneTreeBlobClient.ConnectAsync(new() { UnixSocket = Unix, UserName = "Ada" }));
  }

  [Test]
  public async Task CertificateOnlyAccountSurvivesRestartAndObeysOnlineChanges()
  {
    using var ca = TestCertificates.Authority("CA");
    using var trusted = TestCertificates.Public(ca);
    using var tls = TestCertificates.Server(ca);
    using var cert = TestCertificates.Client(ca, "ada");
    using var adminCert = TestCertificates.Client(ca, "admin");
    await ZoneTreeBlobServer.InitializeAsync(root.FullName, ZoneTreeBlobUser.Create("admin", "secret", true));
    ZoneTreeBlobServerOptions options = new()
    {
      DataDirectory = root.FullName, EndPoints = [Tcp], TlsCertificate = tls,
      TlsClientCertificateMode = ZoneTreeBlobClientCertificateMode.VerifyFull, TlsClientCertificateRoots = [trusted]
    };
    await using (var first = await ZoneTreeBlobServer.StartAsync(options))
    {
      await using var admin = await Login(first, trusted, adminCert, "admin");
      await admin.CreateCertificateUserAsync("ada", new() { CanCreate = true });
      Assert.That((await admin.GetUsersAsync()).Single(u => u.Name == "ada").IsCertificateOnly);
    }
    await using var server = await ZoneTreeBlobServer.StartAsync(options);
    await using var ada = await Login(server, trusted, cert, "ada", null);
    await ada.CreateContainerAsync("docs");
    await Refused(Login(server, trusted, adminCert, "ada", null));
    await server.DisableUserAsync("ada");
    await Refused(Login(server, trusted, cert, "ada", null));
    await server.EnableUserAsync("ada");
    await server.ChangePasswordAsync("ada", "secret");
    await Refused(Login(server, trusted, cert, "ada", null));
    await using var converted = await Login(server, trusted, cert);
    await converted.GetContainerAsync("docs");
  }

  [TestCase(true)]
  [TestCase(false)]
  [Platform("Linux")]
  public async Task UnixPeerNameIsMandatoryEvenWithAValidPasswordAndNeverAppliesToTcp(bool activated)
  {
    var user = Environment.UserName;
    var socket = new UnixDomainSocketEndPoint(Unix);
    using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    using var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    if (activated)
    {
      tcp.Bind(Tcp);
      tcp.Listen();
      unix.Bind(socket);
      unix.Listen();
    }
    await using var host = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Path.Combine(root.FullName, "data"), EndPoints = [Tcp, socket], UnixPeerLogins = true,
      ListenSockets = activated ? [tcp, unix] : [],
      Users = [ZoneTreeBlobUser.Create(user, "secret", true), ZoneTreeBlobUser.Create("other-" + user, "secret")]
    });
    ValueTask<ZoneTreeBlobClient> Local(string name, string password = null) =>
        ZoneTreeBlobClient.ConnectAsync(new() { UserName = name, Password = password, UnixSocket = Unix });
    await using var login = await Local(user);
    Assert.That(await login.GetUsersAsync(), Has.Count.EqualTo(2));
    await Refused(Local("other-" + user));
    await Refused(Local("other-" + user, "secret"));
    await Refused(Local(user, "wrong"));
    await Refused(Login(host, null, null, user, "wrong"));
    await using var remote = await Login(host, null, null, "other-" + user);
    await host.SetPermissionsAsync("other-" + user, new() { IsAdmin = true });
    await host.DisableUserAsync(user);
    await Refused(Local(user));
  }

  [Test]
  public async Task PrivateRootDoesNotBypassServerNameValidation()
  {
    using var ca = TestCertificates.Authority("CA");
    using var tls = TestCertificates.Server(ca, "elsewhere.example");
    using var trusted = TestCertificates.Public(ca);
    using var cert = TestCertificates.Client(ca, "ada");
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      EndPoints = [Tcp], DataDirectory = root.FullName, Users = [ZoneTreeBlobUser.Create("ada", "secret")],
      TlsCertificate = tls, TlsClientCertificateMode = ZoneTreeBlobClientCertificateMode.VerifyFull,
      TlsClientCertificateRoots = [trusted]
    });
    await Refused(Login(server, trusted, cert));
  }

  [TestCase(true, true)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(false, false)]
  public async Task AnonymousAccessIsIndependentOfTcpEncryption(bool tls, bool allowAnonymous)
  {
    using var ca = TestCertificates.Authority("TEST");
    using var certificate = tls ? TestCertificates.Server(ca) : null;
    using var trusted = tls ? TestCertificates.Public(ca) : null;
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.FullName, EndPoints = [Tcp], TlsCertificate = certificate,
      Users = [ZoneTreeBlobUser.Create("anonymous", "secret", true)],
      AllowAnonymousAccess = allowAnonymous, AllowUnencryptedTcp = !tls
    });
    ZoneTreeBlobClientOptions Options(bool guest, string password = null) => new()
    {
      Host = "LOCALHOST", Port = Port(server), TlsRootCertificate = trusted, AllowUnencryptedTcp = !tls,
      Anonymous = guest, UserName = guest ? null : "anonymous", Password = password
    };
    await using var admin = await ZoneTreeBlobClient.ConnectAsync(Options(false, "secret"));
    await Refused(ZoneTreeBlobClient.ConnectAsync(Options(false, "wrong")));
    var guestLogin = ZoneTreeBlobClient.ConnectAsync(Options(true));
    if (!allowAnonymous)
    {
      await Refused(guestLogin);
      return;
    }
    await using var guest = await guestLogin;
    await admin.CreateContainerAsync("private");
    var shared = await admin.CreateContainerAsync("shared", new() { Permissions = new() { Everyone = BlobPermissions.Read } });
    var bytes = new byte[512 * 1024];
    new Random(7).NextBytes(bytes);
    await shared.UploadAsync("sample", bytes);
    Assert.That(await guest.GetContainerNamesAsync(), Is.EqualTo(new[] { "shared" }));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.GetContainerAsync("private"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.GetOrCreateContainerAsync("new"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.GetUsersAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.Maintenance.CompactAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.Backups.CreateAsync("backup"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.DrainAsync());
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.SyncWalAsync());
    var files = await guest.GetContainerAsync("shared");
    await using (var download = await files.DownloadAsync("sample"))
    {
      var read = new byte[bytes.Length];
      await download.Content.ReadExactlyAsync(read);
      Assert.That(read, Is.EqualTo(bytes));
    }
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => files.UploadAsync("another", bytes));
    await admin.SetContainerPermissionsAsync("shared", new() { Everyone = BlobPermissions.Write });
    await files.UploadAsync("another", bytes);
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => files.DownloadAsync("another"));
    await admin.SetContainerPermissionsAsync("shared", ObjectPermissions.Private("anonymous"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => files.DeleteAsync("another"));
    Assert.That(await guest.GetContainerNamesAsync(), Is.Empty);
  }

  [Test]
  public async Task AnonymousCreatorsShareDataAcrossConnectionsAndRestartsWithoutAnAccount()
  {
    ZoneTreeBlobServerOptions options = new()
    {
      DataDirectory = Path.Combine(root.FullName, "data"), EndPoints = [Tcp, new UnixDomainSocketEndPoint(Unix)],
      Users = [], AllowAnonymousAccess = true, AllowAnonymousContainerCreation = true
    };
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    {
      await using var guest = await ZoneTreeBlobClient.ConnectAsync(new() { Anonymous = true, UnixSocket = Unix });
      var files = await guest.CreateContainerAsync("shared");
      await files.UploadAsync("example", "test"u8.ToArray());
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.DeleteContainerAsync("shared"));
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guest.GetServerStatisticsAsync());
      Assert.That(await server.GetUsersAsync(), Is.Empty);
    }
    await using var restarted = await ZoneTreeBlobServer.StartAsync(options);
    await using var other = await ZoneTreeBlobClient.ConnectAsync(new() { Anonymous = true, Port = Port(restarted) });
    var reopened = await other.GetOrCreateContainerAsync("shared");
    Assert.That((await reopened.GetPropertiesAsync("example")).Size, Is.EqualTo(4));
    Assert.That(await reopened.DeleteAsync("example"), Is.True);
  }

  [Test, Platform("Linux")]
  public async Task AnonymousTcpAccessDoesNotOverrideUnixPeerLogins()
  {
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Path.Combine(root.FullName, "data"), EndPoints = [Tcp, new UnixDomainSocketEndPoint(Unix)],
      UnixPeerLogins = true, AllowAnonymousAccess = true, Users = [ZoneTreeBlobUser.Create(Environment.UserName, "secret", true)]
    });
    await Refused(ZoneTreeBlobClient.ConnectAsync(new() { Anonymous = true, UnixSocket = Unix }));
    await using var guest = await ZoneTreeBlobClient.ConnectAsync(new() { Anonymous = true, Port = Port(server) });
    await using var owner = await ZoneTreeBlobClient.ConnectAsync(new() { UserName = Environment.UserName, UnixSocket = Unix });
    Assert.That(await owner.GetUsersAsync(), Has.Count.EqualTo(1));
    Assert.That(await guest.GetContainerNamesAsync(), Is.Empty);
  }

  [Test]
  public async Task AnonymousAccessAloneDoesNotOpenUnencryptedRemoteTcp()
  {
    await Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.FullName, EndPoints = [new IPEndPoint(IPAddress.Any, 0)],
      Users = [], AllowAnonymousAccess = true
    }));
  }

  [Test]
  public async Task ContradictoryOptionsFailBeforeConnectingOrCreatingData()
  {
    using var ca = TestCertificates.Authority("CA");
    using var tls = TestCertificates.Server(ca);
    foreach (var options in new ZoneTreeBlobClientOptions[]
    {
      new() { Anonymous = true, UserName = "admin" },
      new() { Anonymous = true, Password = "secret" },
      new() { Anonymous = true, TlsClientCertificate = tls },
      new() { Anonymous = true, AllowUnencryptedTcp = true, UseTls = true },
      new() { Anonymous = true, AllowUnencryptedTcp = true, TlsRootCertificate = ca },
      new() { Anonymous = true, AllowUnencryptedTcp = true, UnixSocket = Unix }
    })
      await Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeBlobClient.ConnectAsync(options));
    foreach (var options in new ZoneTreeBlobServerOptions[]
    {
      new() { DataDirectory = root.FullName, AllowAnonymousContainerCreation = true },
      new() { DataDirectory = root.FullName, AllowUnencryptedTcp = true, TlsCertificate = tls },
      new() { DataDirectory = root.FullName, AllowAnonymousAccess = true, TlsCertificate = tls,
          TlsClientCertificateMode = ZoneTreeBlobClientCertificateMode.VerifyFull, TlsClientCertificateRoots = [ca] }
    })
      await Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeBlobServer.StartAsync(options));
    Assert.That(root.GetFileSystemInfos(), Is.Empty);
  }

  [Test]
  public async Task InvalidTlsSettingsFailBeforeOpeningStorage()
  {
    await Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.FullName, TlsClientCertificateMode = ZoneTreeBlobClientCertificateMode.VerifyFull
    }));
    Assert.That(root.GetFileSystemInfos(), Is.Empty);
  }
}
