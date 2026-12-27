using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ZoneTree.BlobStorage.Server.Tests;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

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
      "ZTBLOBD_UNIX_PEER_LOGINS" => OperatingSystem.IsLinux() ? "true" : null,
      "ZTBLOBD_DRAIN_TIMEOUT" => "9",
      "ZTBLOBD_MAX_CONCURRENT_HANDLERS" => "128",
      "ZTBLOBD_STORAGE_SYNCHRONOUS" => "normal",
      "ZTBLOBD_STORAGE_INLINE_SIZE" => "1KiB",
      "ZTBLOBD_STORAGE_DISK_SEGMENT_OPTIONS_MODE" => "SingleDiskSegment",
      "ZTBLOBD_STORAGE_MAINTAINER_OPTIONS_MERGE_THRESHOLD" => "200",
      "ZTBLOBD_STORAGE_VOLUME_SIZE" => "64MiB",
      "ZTBLOBD_LISTEN" => "127.0.0.1:2345",
      _ => null
    };
    var result = await Cli.RunAsync(["init", "--drain-timeout", "4", "--max-concurrent-handlers", "32", "--storage-synchronous", "full", "--storage-inline-size", "2KiB",
        "--storage-maintainer-options-merge-threshold", "150", "--listen", "localhost:7801",
        "--listen", "[::1]:7802"], EnvironmentValue, default);
    Assert.That(result, Is.Zero);
    var config = root.ReadConfig();
    Assert.That(config.MaxConcurrentHandlers, Is.EqualTo(32));
    Assert.That(config.UnixPeerLogins, Is.EqualTo(OperatingSystem.IsLinux()));
    Assert.That(config.DrainTimeoutSeconds, Is.EqualTo(4));
    Assert.That(config.Schema, Is.EqualTo(DaemonConfig.SchemaUrl));
    Assert.That(config.Storage.MaintainerOptions.MergeThreshold, Is.EqualTo(150));
    Assert.That(config.Storage.DiskSegmentOptions.Mode, Is.EqualTo(Options.DiskSegmentMode.SingleDiskSegment));
    Assert.That(config.Storage.Synchronous, Is.EqualTo(SynchronousMode.Full));
    Assert.That(Cli.StorageSettings(config.Storage, new(_ => null, new())).Synchronous, Is.EqualTo(SynchronousMode.Full));
    Assert.That(config.Storage.InlineSize, Is.EqualTo(2048));
    Assert.That(config.Storage.VolumeSize, Is.EqualTo(64L << 20));
    Assert.That(config.Addresses(root.Root).Take(2), Is.EqualTo(new[] { "127.0.0.1:7801", "[::1]:7802" }));
    foreach (var path in root.PrivateFiles)
      if (OperatingSystem.IsWindows())
        Assert.That(LocalFiles.IsPrivate(new FileInfo(path).GetAccessControl()), Is.True, path);
      else
        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(DataRoot.PrivateMode), path);
  }

  [Test, Platform("Win")]
  public async Task PeerLoginsNeedLinux()
  {
    var root = new DataRoot(directory.FullName);
    Assert.That(await Cli.RunAsync(["init", "--data", root.Root, "--unix-peer-logins"],
        name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null, default), Is.EqualTo(2));
    Assert.That(File.Exists(root.ConfigFile), Is.False);
  }

  [Test]
  public async Task NetworkOptInsPersistAndLeaveMetricsRequirementsIntact()
  {
    var root = new DataRoot(directory.FullName);
    var result = await Cli.RunAsync(["init", "--data", root.Root, "--listen", "192.0.2.1:7800",
        "--allow-unencrypted-tcp", "--allow-anonymous-access", "--allow-anonymous-container-creation"],
        name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null, default);
    Assert.That(result, Is.Zero);
    var config = root.ReadConfig();
    Assert.That(config.AllowUnencryptedTcp && config.AllowAnonymousAccess && config.AllowAnonymousContainerCreation);
    Assert.That(config.Addresses(root.Root), Does.Contain("192.0.2.1:7800"));
    Assert.Throws<ArgumentException>(() => (config with { AllowUnencryptedTcp = false }).EndPoints(root.Root));
    Assert.Throws<ArgumentException>(() => (config with { AllowAnonymousAccess = false }).EndPoints(root.Root));
    Assert.Throws<ArgumentException>(() => (config with { Certificate = "server.pem" }).EndPoints(root.Root));
    Assert.Throws<ArgumentException>(() => (config with { MetricsListen = "192.0.2.1:9800" }).EndPoints(root.Root));
  }

  [Test]
  public void PartialEngineSettingsKeepDefaultsAndApplyOverridesWithoutMutatingTheFileModel()
  {
    var root = new DataRoot(directory.FullName);
    File.WriteAllText(root.ConfigFile, """
        { "storage": {
            "volumeSize": "64MiB",
            "inlineSize": "1KiB",
            "diskSegmentOptions": { "compressionBlockSize": "2MiB", "keyCacheSize": 321, "mode": "SingleDiskSegment" },
            "maintainerOptions": { "periodicCompactionInterval": "00:20:00" },
            "writeAheadLogOptions": { "maximumChunkSize": "16MiB", "compressionMethod": "Zstd" }
        } }
        """);
    var original = root.ReadConfig().Storage;
    var problems = new ConfigProblems();
    var storage = Cli.StorageSettings(original, new(name => name switch
    {
      "storage-disk-segment-options-key-cache-size" => "654",
      "storage-maintainer-options-enable-inactive-cache-cleanup" => "false",
      "storage-write-ahead-log-options-compression-block-size" => "64KiB",
      _ => null
    }, problems));
    problems.ThrowIfAny();
    Assert.That(storage.DiskSegmentOptions.KeyCacheSize, Is.EqualTo(654));
    Assert.That(original.DiskSegmentOptions.KeyCacheSize, Is.EqualTo(321));
    Assert.That(storage.MaintainerOptions.EnableInactiveCacheCleanup, Is.False);
    Assert.That(original.MaintainerOptions.EnableInactiveCacheCleanup, Is.True);
    Assert.That(storage.MaintainerOptions.EnablePeriodicCompaction, Is.True);
    Assert.That(storage.MaintainerOptions.PeriodicCompactionInterval, Is.EqualTo(TimeSpan.FromMinutes(20)));
    Assert.That(storage.DiskSegmentOptions.DefaultSparseArrayStepSize, Is.EqualTo(64));
    Assert.That(storage.DiskSegmentOptions.Mode, Is.EqualTo(Options.DiskSegmentMode.SingleDiskSegment));
    Assert.That(storage.DiskSegmentOptions.CompressionBlockSize, Is.EqualTo(2 << 20));
    Assert.That(storage.WriteAheadLogOptions.CompressionBlockSize, Is.EqualTo(64 << 10));
    Assert.That(storage.WriteAheadLogOptions.CompressionMethod, Is.EqualTo(Options.CompressionMethod.Zstd));
    Assert.That(storage.WriteAheadLogOptions.MaximumChunkSize, Is.EqualTo(16 << 20));
    Assert.That(storage.Synchronous, Is.EqualTo(SynchronousMode.Normal));
    Assert.That(storage.InlineSize, Is.EqualTo(1024));
    Assert.That(storage.VolumeSize, Is.EqualTo(64L << 20));
    File.WriteAllText(root.ConfigFile, """{"Storage":{"MaintainerOptions":{"unknown":true}}}""");
    Assert.Throws<JsonException>(() => root.ReadConfig());
  }

  [TestCase("1")]
  [TestCase("\"off\"")]
  public void InvalidSyncModesAreRejectedInConfiguration(string value)
  {
    var root = new DataRoot(directory.FullName);
    File.WriteAllText(root.ConfigFile, $$$"""{"Storage":{"Synchronous":{{{value}}}}}""");
    Assert.Throws<JsonException>(() => root.ReadConfig());
  }

  [Test]
  public void AddressAndPortLoadWithoutFetchingTheEditorSchema()
  {
    var root = new DataRoot(directory.FullName);
    File.WriteAllText(root.ConfigFile, """{"$schema":"missing.json","Address":"127.0.0.1","Port":8150}""");
    Assert.That(root.ReadConfig().Addresses(root.Root), Is.EqualTo(new[] { "127.0.0.1:8150" }));
    File.WriteAllText(root.ConfigFile, """{"MaxConnection":12}""");
    Assert.Throws<JsonException>(() => root.ReadConfig());
  }

  [Test]
  public async Task HandlerLimitDefaultsToSqlConcurrencyAndAcceptsEnvironmentOverrides()
  {
    var root = new DataRoot(directory.FullName);
    Assert.That(new DaemonConfig().MaxConcurrentHandlers, Is.EqualTo(256));
    Assert.That(await Cli.RunAsync(["init", "--data", root.Root], name => name switch
    {
      "ZTBLOBD_ADMIN_PASSWORD" => "example",
      "ZTBLOBD_MAX_CONCURRENT_HANDLERS" => "1024",
      _ => null
    }, default), Is.Zero);
    Assert.That(root.ReadConfig().MaxConcurrentHandlers, Is.EqualTo(1024));
  }

  [Test]
  public async Task AccessFlagsOverrideTheEnvironmentIndependently()
  {
    var root = new DataRoot(directory.FullName);
    var result = await Cli.RunAsync(["init", "--data", root.Root, "--allow-anonymous-container-creation=false"],
        name => name switch
        {
          "ZTBLOBD_ADMIN_PASSWORD" => "example",
          "ZTBLOBD_ALLOW_ANONYMOUS_ACCESS" or "ZTBLOBD_ALLOW_ANONYMOUS_CONTAINER_CREATION" or "ZTBLOBD_ALLOW_UNENCRYPTED_TCP" => "true",
          _ => null
        }, default);
    Assert.That(result, Is.Zero);
    var config = root.ReadConfig();
    Assert.That(config.AllowUnencryptedTcp && config.AllowAnonymousAccess);
    Assert.That(config.AllowAnonymousContainerCreation, Is.False);
  }

  [TestCase("--drain-timeout", "-1")]
  [TestCase("--tls-client-certificates", "verify-ca")]
  [TestCase("--tls-client-certificates", "optional")]
  [TestCase("--tls-client-ca", "roots.pem")]
  [TestCase("--max-concurrent-handlers", "0")]
  [TestCase("--max-concurrent-handlers", "1025")]
  [TestCase("--storage-mutable-segment-max-item-count", "999")]
  [TestCase("--storage-disk-segment-max-item-count", "9999")]
  [TestCase("--storage-disk-segment-options-key-cache-size", "-1")]
  [TestCase("--storage-disk-segment-options-compression-method", "4")]
  [TestCase("--storage-disk-segment-options-compression-block-size", "512KiB")]
  [TestCase("--storage-maintainer-options-periodic-compaction-interval", "00:00:00")]
  [TestCase("--storage-maintainer-options-bottom-segments-size-ratio", "NaN")]
  [TestCase("--storage-write-ahead-log-options-maximum-chunk-size", "0")]
  [TestCase("--storage-write-ahead-log-options-mode", "None")]
  [TestCase("--listen", "*:7800")]
  [TestCase("--storage-volume-size", "7MiB")]
  [TestCase("--storage-synchronous", "off")]
  [TestCase("--storage-synchronous", "1")]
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

  static async Task<(int Code, string[] Errors)> RunAsync(string[] args, Func<string, string> environment)
  {
    var error = Console.Error;
    using var writer = new StringWriter();
    Console.SetError(writer);
    try { return (await Cli.RunAsync(args, environment, default), writer.ToString().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n')); }
    finally { Console.SetError(error); }
  }

  [Test]
  public async Task AStartShowsEveryProblemOfTheFileTheEnvironmentAndTheFlags()
  {
    var data = Path.Combine(directory.FullName, "data");
    Assert.That(await Cli.RunAsync(["init", "--data", data], name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null, default), Is.Zero);
    File.WriteAllText(Path.Combine(data, "ztblobd.json"), """
        {
          "Listen": ["0.0.0.0:7800", "nowhere"], "MaxConnections": 0, "MetricsListen": "127.0.0.1", "TlsClientCa": "missing-ca.pem",
          "Storage": { "VolumeSize": 5, "StageLifetime": "00:00:00", "MaintainerOptions": { "MergeThreshold": -1 } },
          "Backup": { "Directory": "a", "Server": "b", "KeepLast": 0, "KeepDaily": 0 },
          "Pull": [{ "Server": "media:0", "User": "keeper", "Interval": "01:00:00", "PasswordFile": "missing" }, null]
        }
        """);
    var (code, errors) = await RunAsync(["run", "--data", data, "--drain-timeout", "soon", "--allow-anonymous-container-creation"],
        name => name switch { "ZTBLOBD_MAX_UPLOADS_PER_CONNECTION" => "many", "ZTBLOBD_STORAGE_INLINE_SIZE" => "1XB", _ => null });
    Assert.That(code, Is.EqualTo(2));
    Assert.That(errors, Has.All.StartsWith("ztblobd run: "));
    string[] expected = ["--drain-timeout received 'soon'. Expected a whole number.", "--max-uploads-per-connection received 'many'",
        "--storage-inline-size received '1XB'", "'nowhere'", "0.0.0.0:7800 is a network address", "MaxConnections ('0')", "Metrics endpoint: ",
        "--tls-client-ca requires", "TlsClientCa: cannot find the file " + Path.Combine(data, "missing-ca.pem"), "AllowAnonymousContainerCreation requires",
        "VolumeSize ('5')", "StageLifetime ('00:00:00')", "MaintainerOptions.MergeThreshold", "Backup: Back up to a directory or to a server",
        "Backup: KeepLast keeps", "Backup: KeepDaily keeps", "Pull 1: Pulling backups needs", "Pull 1: 'media:0' is not a server",
        "Pull 1: PasswordFile: cannot find the file", "Pull 2: The entry is empty."];
    foreach (var problem in expected)
      Assert.That(errors.Count(line => line.Contains(problem)), Is.EqualTo(1), $"{problem}\n{string.Join('\n', errors)}");
    Assert.That(errors, Has.Length.EqualTo(expected.Length), string.Join('\n', errors));
  }

  [Test]
  public async Task ANewServerShowsEveryProblemOfItsFlags()
  {
    var data = Path.Combine(directory.FullName, "data");
    var (code, errors) = await RunAsync(["init", "--data", data, "--listen", "192.0.2.1:7800", "--storage-volume-size", "1", "--max-connections", "x",
        "--backup-keep-last", "x"], name => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null);
    Assert.That(code, Is.EqualTo(2));
    Assert.That(errors, Has.Length.EqualTo(4), string.Join('\n', errors));
    Assert.That(errors, Has.One.Contains("--backup-keep-last received 'x'"));
    Assert.That(File.Exists(Path.Combine(data, "ztblobd.json")), Is.False);
  }

  const string Pull = """{"Server":"media.example.com","User":"backup","PasswordFile":"secret","Directory":"media","Interval":"1.00:00:00","KeepDaily":14}""";

  [Test]
  public void ServersToPullComeFromTheFile()
  {
    var root = new DataRoot(directory.FullName);
    TestFiles.WriteEncryptedPassword(Path.Combine(root.Root, "secret"), "password");
    File.WriteAllText(root.ConfigFile, $$"""{"Pull":[{{Pull}}]}""");
    var pull = root.ReadConfig().Pull.Single();
    pull.Validate(scheduled: true);
    using var access = pull.Open(root.Root, () => null);
    Assert.That(access.Options.Location.ToString(), Is.EqualTo(Path.Combine(root.Root, "media")));
    Assert.That((access.Options.Interval, access.Options.KeepDaily), Is.EqualTo((TimeSpan.FromDays(1), 14)));
    Assert.That((access.Server.Host, access.Server.Port, access.Server.UserName, access.Server.Password),
        Is.EqualTo(("media.example.com", DaemonConfig.DefaultPort, "backup", "password")));
  }

  [TestCase("\"User\":\"backup\",", "")]
  [TestCase("\"Directory\":\"media\",", "")]
  [TestCase("\"Interval\":\"1.00:00:00\",", "")]
  [TestCase("1.00:00:00", "00:00:00.1")]
  [TestCase("\"KeepDaily\":14", "\"KeepDaily\":0")]
  [TestCase("\"KeepDaily\":14", "\"Container\":\"main\"")]
  [TestCase("\"KeepDaily\":14", "\"TlsClientKey\":\"key\"")]
  [TestCase("media.example.com", "media.example.com:0")]
  [TestCase("secret", "missing")]
  public async Task AnInvalidPullStopsTheStart(string text, string replacement)
  {
    var data = Path.Combine(directory.FullName, "data");
    string Env(string name) => name == "ZTBLOBD_ADMIN_PASSWORD" ? "example" : null;
    Assert.That(await Cli.RunAsync(["init", "--data", data, "--port", "0"], Env, default), Is.Zero);
    TestFiles.WriteEncryptedPassword(Path.Combine(data, "secret"), "password");
    File.WriteAllText(Path.Combine(data, "ztblobd.json"), $$"""{"Port":0,"Pull":[{{Pull.Replace(text, replacement)}}]}""");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    Assert.That(await Cli.RunAsync(["run", "--data", data], Env, stop.Token), Is.Not.Zero);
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
    Check(definitions.GetProperty("backup"), typeof(BackupConfig));
    Check(definitions.GetProperty("pull"), typeof(PullConfig));
    Check(definitions.GetProperty("diskSegmentOptions"), typeof(Options.DiskSegmentOptions));
    Check(definitions.GetProperty("maintainerOptions"), typeof(BlobMaintainerOptions));
    Check(definitions.GetProperty("writeAheadLogOptions"), typeof(BlobWriteAheadLogOptions));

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
    var start = Path.GetPathRoot(Path.GetFullPath("."));
    var address = "unix:" + start + new string('s', limit - start.Length - 2) + "é";
    Assert.That(DaemonConfig.TryParseEndPoint(address, out _, out _), Is.True);
    Assert.That(DaemonConfig.TryParseEndPoint(address + "s", out _, out var error), Is.False);
    Assert.That(error, Does.Contain($"{limit} bytes"));
  }

  [Test, Platform("Linux")]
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
