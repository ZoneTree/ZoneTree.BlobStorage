using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ConfigTests
{
  DirectoryInfo directory;

  [SetUp]
  public void Create() => directory = Directory.CreateTempSubdirectory("ztb-");

  [TearDown]
  public void Delete() => directory.Delete(recursive: true);

  [Test]
  public async Task InitResolvesFlagsOverEnvironmentAndPersistsSettings()
  {
    var root = new DataRoot(directory.FullName);
    string EnvironmentValue(string name) => name switch
    {
      "ZTBLOBD_DATA_ROOT" => root.Root,
      "ZTBLOBD_ADMIN_PASSWORD" => "example",
      "ZTBLOBD_STORAGE_INLINE_SIZE" => "1KiB",
      "ZTBLOBD_STORAGE_VOLUME_SIZE" => "64MiB",
      "ZTBLOBD_LISTEN" => "127.0.0.1:2345",
      _ => null
    };
    var result = await Cli.RunAsync(["init", "--storage-inline-size", "2KiB", "--listen", "localhost:7801",
        "--listen", "[::1]:7802"], EnvironmentValue, default);
    Assert.That(result, Is.Zero);
    var config = root.ReadConfig();
    Assert.That(config.Schema, Is.EqualTo(DaemonConfig.SchemaUrl));
    Assert.That(config.Storage.InlineSize, Is.EqualTo(2048));
    Assert.That(config.Storage.VolumeSize, Is.EqualTo(64L << 20));
    Assert.That(config.Addresses(root.Root).Take(2), Is.EqualTo(new[] { "127.0.0.1:7801", "[::1]:7802" }));
    foreach (var path in root.PrivateFiles)
      Assert.That(File.GetUnixFileMode(path), Is.EqualTo(DataRoot.PrivateMode));
  }

  [Test]
  public void LegacyListenerAndLocalSchemaAreReadWithoutNetworkAccess()
  {
    var root = new DataRoot(directory.FullName);
    File.WriteAllText(root.ConfigFile, """{"$schema":"missing.json","Address":"127.0.0.1","Port":8150}""");
    Assert.That(root.ReadConfig().Addresses(root.Root), Is.EqualTo(new[] { "127.0.0.1:8150" }));
    File.WriteAllText(root.ConfigFile, """{"MaxConnection":12}""");
    Assert.Throws<JsonException>(() => root.ReadConfig());
  }

  [TestCase("--listen", "*:7800")]
  [TestCase("--storage-volume-size", "7MiB")]
  [TestCase("--storage-inline-size", "65KiB")]
  [TestCase("--storage-compaction-interval", "invalid")]
  public async Task InvalidSettingsLeaveNoConfiguration(string flag, string value)
  {
    var root = new DataRoot(directory.FullName);
    var result = await Cli.RunAsync(["init", "--data", root.Root, flag, value],
        name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null, default);
    Assert.That(result, Is.EqualTo(2));
    Assert.That(File.Exists(root.ConfigFile), Is.False);
  }

  [Test]
  public void EditorSchemaCoversEverySettingAndRejectsUnknownProperties()
  {
    using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ztblobd.schema.json")));
    var root = schema.RootElement;
    Assert.That(root.GetProperty("$id").GetString(), Is.EqualTo(DaemonConfig.SchemaUrl));
    var definitions = root.GetProperty("definitions");
    Check(root, typeof(DaemonConfig));
    Check(definitions.GetProperty("storage"), typeof(BlobStorageOptions));

    static void Check(JsonElement schema, Type model)
    {
      var properties = ConfigJson.Default.GetTypeInfo(model).Properties.Select(property => property.Name);
      Assert.That(schema.GetProperty("properties").EnumerateObject().Select(property => property.Name), Is.EquivalentTo(properties), model.Name);
      Assert.That(schema.GetProperty("additionalProperties").GetBoolean(), Is.False);
    }
  }

  [Test]
  public void UnixSocketPathLimitCountsUtf8BytesIncludingTheTerminator()
  {
    const int limit = 107;
    var address = "unix:/" + new string('s', limit - 3) + "é";
    Assert.That(DaemonConfig.TryParseEndPoint(address, out _, out _), Is.True);
    Assert.That(DaemonConfig.TryParseEndPoint(address + "s", out _, out var error), Is.False);
    Assert.That(error, Does.Contain($"{limit} bytes"));
  }

  [Test]
  public void ReadinessGoesToTheNotifySocket()
  {
    var path = Path.Combine(directory.FullName, "n.sock");
    using (var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified))
    {
      listener.Bind(new UnixDomainSocketEndPoint(path));
      Assert.That(Systemd.Notify(path, "READY=1\nSTATUS=Serving"), Is.True);
      Assert.That(Receive(listener), Is.EqualTo("READY=1\nSTATUS=Serving"));
    }
    {
      // The abstract namespace: '@' in NOTIFY_SOCKET stands for the leading NUL.
      var name = "ztd-" + Guid.NewGuid().ToString("N");
      using var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
      listener.Bind(new UnixDomainSocketEndPoint("\0" + name));
      Assert.That(Systemd.Notify("@" + name, "STOPPING=1"), Is.True);
      Assert.That(Receive(listener), Is.EqualTo("STOPPING=1"));
    }
    Assert.That(Systemd.Notify(null, "READY=1"), Is.False, "Outside systemd it does nothing.");
    Assert.That(Systemd.ListenSockets(_ => null), Is.Empty);
    Assert.That(Systemd.ListenSockets(key => key == "LISTEN_FDS" ? "1" : "0"), Is.Empty, "Sockets passed to another process are not ours.");
  }

  static string Receive(Socket socket)
  {
    socket.ReceiveTimeout = 5000;
    var buffer = new byte[256];
    var count = socket.Receive(buffer);
    return Encoding.UTF8.GetString(buffer, 0, count);
  }
}
