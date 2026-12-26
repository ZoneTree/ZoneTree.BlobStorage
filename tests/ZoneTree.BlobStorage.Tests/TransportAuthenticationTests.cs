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
