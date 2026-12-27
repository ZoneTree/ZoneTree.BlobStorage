using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

/// <summary>The daemon's scrape endpoint: what it answers, to whom, and that no client can hold it up.</summary>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class MetricsEndpointTests
{
  static readonly IPEndPoint Loopback = new(IPAddress.Loopback, 0);
  DirectoryInfo directory;

  [SetUp]
  public void Create() => directory = Directory.CreateTempSubdirectory("ztb-");

  [TearDown]
  public void Delete() => directory.Delete(recursive: true);

  static MetricsEndpoint Start(X509Certificate2 certificate = null, string token = null, TimeSpan? timeout = null, string text = "a_total 1\n")
  {
    var endpoint = new MetricsEndpoint(Loopback, certificate, token) { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
    endpoint.Serve(output =>
    {
      if (text == null)
        throw new ObjectDisposedException("server");
      Encoding.UTF8.GetBytes(text, output);
    });
    return endpoint;
  }

  static async Task<Socket> ConnectAsync(MetricsEndpoint endpoint)
  {
    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    await socket.ConnectAsync(IPAddress.Loopback, new Uri(endpoint.Address).Port);
    return socket;
  }

  static async Task<string> SendAsync(MetricsEndpoint endpoint, string request)
  {
    using var socket = await ConnectAsync(endpoint);
    await socket.SendAsync(Encoding.Latin1.GetBytes(request));
    return await ReadAsync(socket);
  }

  static async Task<string> ReadAsync(Socket socket)
  {
    using var memory = new MemoryStream();
    await using var stream = new NetworkStream(socket);
    await stream.CopyToAsync(memory).WaitAsync(TimeSpan.FromSeconds(30));
    return Encoding.UTF8.GetString(memory.ToArray());
  }

  [TestCase("GET /metrics HTTP/1.1\r\nHost: x\r\n\r\n", 200, true)]
  [TestCase("GET /metrics?name=a HTTP/1.0\r\n\r\n", 200, true)]
  [TestCase("HEAD /metrics HTTP/1.1\r\n\r\n", 200, false)]
  [TestCase("GET / HTTP/1.1\r\n\r\n", 404, true)]
  [TestCase("GET /metricsx HTTP/1.1\r\n\r\n", 404, true)]
  [TestCase("POST /metrics HTTP/1.1\r\nContent-Length: 4\r\n\r\nbody", 405, false)]
  [TestCase("GET /metrics\r\n\r\n", 400, false)]
  [TestCase("GET /metrics SMTP/1.1\r\n\r\n", 400, false)]
  public async Task RequestsGetTheirStatus(string request, int status, bool hasBody)
  {
    await using var endpoint = Start();
    var reply = await SendAsync(endpoint, request);
    var parts = reply.Split("\r\n\r\n", 2);
    Assert.That(parts[0], Does.StartWith($"HTTP/1.1 {status} ").And.Contain("Connection: close"));
    Assert.That(parts[1].Length != 0, Is.EqualTo(hasBody), reply);
    if (status == 200)
      Assert.That(parts[0], Does.Contain("Content-Length: 10").And.Contain("Content-Type: text/plain; version=0.0.4; charset=utf-8"));
  }

  [Test]
  public async Task AHeadThatIsTooLongIsRefusedAndASplitOneIsRead()
  {
    await using var endpoint = Start();
    Assert.That(await SendAsync(endpoint, "GET /metrics HTTP/1.1\r\nA: " + new string('a', 9000) + "\r\n\r\n"), Does.StartWith("HTTP/1.1 431 "));
    using var socket = await ConnectAsync(endpoint);
    foreach (var piece in new[] { "GET /met", "rics HTTP/1.1\r\nHost: x\r", "\n\r", "\n" })
    {
      await socket.SendAsync(Encoding.Latin1.GetBytes(piece));
      await Task.Delay(20);
    }
    Assert.That(await ReadAsync(socket), Does.StartWith("HTTP/1.1 200 ").And.EndWith("a_total 1\n"));
  }

  [TestCase(null, 401)]
  [TestCase("Bearer wrong", 401)]
  [TestCase("Basic c2VjcmV0", 401)]
  [TestCase("Bearer secret2", 401)]
  [TestCase("bearer secret", 200)]
  public async Task ATokenGuardsEveryPath(string authorization, int status)
  {
    await using var endpoint = Start(token: "secret");
    var header = authorization == null ? null : $"authorization:  {authorization} \r\n";
    var reply = await SendAsync(endpoint, $"GET /metrics HTTP/1.1\r\n{header}\r\n");
    Assert.That(reply, Does.StartWith($"HTTP/1.1 {status} "));
    if (status != 401)
      return;
    Assert.That(reply, Does.Contain("WWW-Authenticate: Bearer").And.Not.Contain("a_total"));
    Assert.That(await SendAsync(endpoint, $"GET /other HTTP/1.1\r\n{header}\r\n"), Does.StartWith("HTTP/1.1 401 "));
  }

  [Test]
  public async Task TlsServesAClientThatTrustsTheCertificate()
  {
    using var authority = TestCertificates.Authority("CA");
    using var certificate = TestCertificates.Server(authority);
    var text = string.Concat(Enumerable.Range(0, 100_000).Select(i => $"a_total{{i=\"{i}\"}} 1\n"));
    await using var endpoint = Start(certificate, "secret", text: text);
    Assert.That(endpoint.Address, Does.StartWith("https://127.0.0.1:"));
    using var handler = new HttpClientHandler
    {
      ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented.RawData.AsSpan().SequenceEqual(certificate.RawData)
    };
    using var client = new HttpClient(handler);
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret");
    Assert.That(await client.GetStringAsync(endpoint.Address), Is.EqualTo(text));
    Assert.That(await SendAsync(endpoint, "GET /metrics HTTP/1.1\r\nAuthorization: Bearer secret\r\n\r\n"), Does.Not.Contain("a_total"));
  }

  [Test]
  public async Task IdleClientsLoseTheirTurnAndHoldNoShutdown()
  {
    var idle = new List<Socket>();
    try
    {
      await using (var endpoint = Start(timeout: TimeSpan.FromSeconds(1)))
      {
        for (var i = 0; i < 40; ++i)
          idle.Add(await ConnectAsync(endpoint));
        Assert.That(await SendAsync(endpoint, "GET /metrics HTTP/1.1\r\n\r\n"), Does.StartWith("HTTP/1.1 200 "));
      }
      var stopping = Start();
      idle.Add(await ConnectAsync(stopping));
      await stopping.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
      await Assert.CatchAsync<Exception>(async () => { using var refused = await ConnectAsync(stopping); });
    }
    finally
    {
      foreach (var socket in idle)
        socket.Dispose();
    }
  }

  [Test]
  public async Task AClosedServerIsUnavailable()
  {
    await using var endpoint = Start(text: null);
    Assert.That(await SendAsync(endpoint, "GET /metrics HTTP/1.1\r\n\r\n"), Does.StartWith("HTTP/1.1 503 "));
  }

  [Test]
  public async Task ABusyAddressFailsByName()
  {
    await using var endpoint = Start();
    var address = new IPEndPoint(IPAddress.Loopback, new Uri(endpoint.Address).Port);
    var error = Assert.Throws<IOException>(() => _ = new MetricsEndpoint(address, null, null));
    Assert.That(error.Message, Does.Contain($"Cannot serve metrics on {address}"));
  }

  [TestCase("*:9780", null, null, "TLS and a token")]
  [TestCase("0.0.0.0:9780", "server.pem", null, "TLS and a token")]
  [TestCase("0.0.0.0:9780", null, "token", "TLS and a token")]
  [TestCase("[::]:9780", null, null, "TLS and a token")]
  [TestCase("127.0.0.1", null, null, "names no port")]
  [TestCase("[::1]", null, null, "names no port")]
  [TestCase("nowhere:9780", null, null, "IP address")]
  [TestCase("127.0.0.1:7800", null, null, "blob listener")]
  [TestCase("localhost:7800", null, null, "blob listener")]
  [TestCase("unix:ztblobd.sock", null, null, "blob listener")]
  [TestCase("0.0.0.0:9780", "server.pem", "token", null)]
  [TestCase("127.0.0.1:9780", null, null, null)]
  [TestCase("127.0.0.1:0", null, null, null)]
  [TestCase("unix:metrics.sock", null, null, null)]
  [TestCase("", null, null, null)]
  public void AnAddressOpenToANetworkNeedsTlsAndAToken(string listen, string certificate, string token, string problem)
  {
    var config = new DaemonConfig
    {
      Listen = ["127.0.0.1:7800", "unix:ztblobd.sock"], MetricsListen = listen, Certificate = certificate, MetricsTokenFile = token
    };
    if (problem == null)
      Assert.That(config.EndPoints(directory.FullName), Has.Length.EqualTo(2));
    else
      Assert.That(Assert.Throws<ArgumentException>(() => config.EndPoints(directory.FullName)).Message, Does.Contain(problem));
  }

  [TestCase("secret\n", "secret")]
  [TestCase("secret", "secret")]
  [TestCase("", null)]
  [TestCase("\n", null)]
  [TestCase("two\nlines\n", null)]
  [TestCase("two words", null)]
  public void ATokenFileHoldsOneWord(string content, string token)
  {
    File.WriteAllText(Path.Combine(directory.FullName, "token"), content);
    var config = new DaemonConfig { MetricsTokenFile = "token" };
    if (token == null)
      Assert.Throws<ArgumentException>(() => config.ReadMetricsToken(directory.FullName));
    else
      Assert.That(config.ReadMetricsToken(directory.FullName), Is.EqualTo(token));
  }

  [Test]
  public async Task FlagsOverrideTheEnvironmentAndTheFile()
  {
    var root = new DataRoot(directory.FullName);
    string Environment(string name) => name switch
    {
      "ZTBLOBD_ADMIN_PASSWORD" => "example",
      "ZTBLOBD_METRICS_LISTEN" => "127.0.0.1:9781",
      "ZTBLOBD_METRICS_TOKEN_FILE" => "token",
      "ZTBLOBD_METRICS_CONTAINERS" => "true",
      _ => null
    };
    Assert.That(await Cli.RunAsync(["init", "--data", root.Root, "--metrics-listen", "127.0.0.1:9782"], Environment, default), Is.Zero);
    var config = root.ReadConfig();
    Assert.That((config.MetricsListen, config.MetricsTokenFile, config.MetricsContainers), Is.EqualTo(("127.0.0.1:9782", "token", true)));
    Assert.That(File.ReadAllText(root.ConfigFile), Does.Contain("MetricsListen"));
  }

  [Test]
  public async Task TheDaemonServesTheServersMetricsAndItsOwn()
  {
    var root = new DataRoot(directory.FullName);
    static string Environment(string name) => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null;
    var socket = Path.Combine(directory.FullName, "m.sock");
    Assert.That(await Cli.RunAsync(["init", "--data", root.Root, "--port", "0", "--metrics-listen", "unix:m.sock"], Environment, default), Is.Zero);
    using var stop = new CancellationTokenSource();
    var running = Cli.RunAsync(["run", "--data", root.Root], Environment, stop.Token);
    using var client = new HttpClient(new SocketsHttpHandler
    {
      ConnectCallback = async (_, token) =>
      {
        var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), token);
        return new NetworkStream(unix, ownsSocket: true);
      }
    });
    await Server.Tests.TestServer.WaitUntilAsync(() => running.IsCompleted || File.Exists(socket));
    var text = await client.GetStringAsync("http://localhost/metrics");
    Assert.That(text, Does.Contain("ztblob_build_info{version=").And.Contain("\nprocess_resident_memory_bytes ")
        .And.Contain("\nprocess_cpu_seconds_total "));
    foreach (var name in OperatingSystem.IsWindows() ? ["process_open_handles"] : new[] { "process_open_fds", "process_max_fds" })
      Assert.That(text, Does.Contain($"\n{name} "));
    await stop.CancelAsync();
    Assert.That(await running.WaitAsync(TimeSpan.FromSeconds(30)), Is.Zero);
    Assert.That(File.Exists(socket), Is.False);
  }
}
