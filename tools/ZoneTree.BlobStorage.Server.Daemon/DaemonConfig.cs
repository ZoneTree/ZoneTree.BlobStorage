using System.Globalization;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZoneTree.BlobStorage.Server.Daemon;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DaemonConfig))]
internal partial class ConfigJson : JsonSerializerContext;

internal sealed record DaemonConfig
{
  internal const string SchemaUrl = "https://raw.githubusercontent.com/ZoneTree/ZoneTree.BlobStorage/main/schemas/ztblobd.schema.json";
  internal const int DefaultPort = 7800;
  internal const string DefaultListen = "127.0.0.1:7800";
  public List<string> Listen { get; init; }
  // Address, Port and UnixSocket apply when Listen is omitted.
  public string Address { get; init; } = "127.0.0.1";
  public int Port { get; init; } = 7800;
  public string UnixSocket { get; init; }
  [JsonPropertyName("$schema")]
  public string Schema { get; init; } = SchemaUrl;
  public bool AllowUnencryptedTcp { get; init; }
  public bool AllowAnonymousAccess { get; init; }
  public bool AllowAnonymousContainerCreation { get; init; }
  public bool UnixPeerLogins { get; init; }
  public string TlsClientCertificates { get; init; } = "none";
  public string TlsClientCa { get; init; }
  public int DrainTimeoutSeconds { get; init; } = 30;

  internal ZoneTreeBlobClientCertificateMode ClientMode => TlsClientCertificates switch
  {
    "none" => ZoneTreeBlobClientCertificateMode.None,
    "verify-ca" => ZoneTreeBlobClientCertificateMode.VerifyCA,
    "verify-full" => ZoneTreeBlobClientCertificateMode.VerifyFull,
    _ => throw new ArgumentException("Expected none, verify-ca or verify-full for TLS client certificates.")
  };

  /// <summary>Checks the encryption and who may log in.</summary>
  internal void CheckTransport(ConfigProblems problems)
  {
    if (DrainTimeoutSeconds < 0)
      problems.Add("The drain timeout cannot be negative.");
    var isEncrypted = Certificate != null || TlsPfx != null;
    ZoneTreeBlobClientCertificateMode? mode = null;
    problems.Check(() => mode = ClientMode);
    foreach (var problem in ZoneTreeBlobServer.AccessProblems(AllowUnencryptedTcp, AllowAnonymousAccess, AllowAnonymousContainerCreation,
        isEncrypted, mode ?? ZoneTreeBlobClientCertificateMode.None))
      problems.Add(problem);
    if (mode == ZoneTreeBlobClientCertificateMode.None && TlsClientCa != null)
      problems.Add("--tls-client-ca requires --tls-client-certificates verify-ca or verify-full.");
    if (mode is ZoneTreeBlobClientCertificateMode.VerifyCA or ZoneTreeBlobClientCertificateMode.VerifyFull)
    {
      if (!isEncrypted)
        problems.Add("Client certificates require a TLS server certificate.");
      if (string.IsNullOrWhiteSpace(TlsClientCa))
        problems.Add("Supply --tls-client-ca with the trusted client authorities.");
    }
    if (UnixPeerLogins && !OperatingSystem.IsLinux())
      problems.Add("--unix-peer-logins requires Linux. Log in with a password or a client certificate.");
  }

  public string TlsPfx { get; init; }
  public string Certificate { get; init; }
  public string PrivateKey { get; init; }
  public int MaxConnections { get; init; } = 1024;
  public int MaxConcurrentHandlers { get; init; } = ZoneTreeBlobServerOptions.DefaultMaxConcurrentHandlers;
  public int MaxUploadsPerConnection { get; init; } = 128;
  public string MetricsListen { get; init; }
  public string MetricsTokenFile { get; init; }
  public bool MetricsContainers { get; init; }
  public BlobStorageOptions Storage { get; init; } = new();
  public BackupConfig Backup { get; init; }
  public List<PullConfig> Pull { get; init; }

  /// <summary>Where the daemon serves metrics; null for nowhere, which an empty setting asks for too.</summary>
  /// <exception cref="ArgumentException">The endpoint is invalid, or open to a network without TLS and a token.</exception>
  internal EndPoint MetricsEndPoint(string root)
  {
    if (string.IsNullOrWhiteSpace(MetricsListen))
      return null;
    if (!TryParseEndPoint(AbsoluteSocket(MetricsListen, root), out var endpoint, out var error, defaultPort: null))
      throw new ArgumentException($"Metrics endpoint: {error}");
    if (IsNetwork(endpoint) && (Certificate == null && TlsPfx == null || string.IsNullOrWhiteSpace(MetricsTokenFile)))
      throw new ArgumentException($"{endpoint} is a network address. Metrics there require TLS and a token. " +
          "Supply --tls-certificate, --tls-key and --metrics-token-file, or use a loopback address.");
    return endpoint;
  }

  /// <summary>The token that requests for metrics need; null for none.</summary>
  internal string ReadMetricsToken(string root)
  {
    if (string.IsNullOrWhiteSpace(MetricsTokenFile))
      return null;
    var token = File.ReadAllText(Path.GetFullPath(MetricsTokenFile, root)).TrimEnd('\r', '\n');
    return token.Length != 0 && token.All(static c => c is > ' ' and < '\x7f') ? token
        : throw new ArgumentException("The metrics token file needs a single line of printable ASCII without spaces.");
  }

  internal static bool IsNetwork(EndPoint endpoint) => endpoint is IPEndPoint ip && !IPAddress.IsLoopback(ip.Address);

  internal sealed record Pem(string Certificate, string Key);
  internal Pem Tls => Certificate == null ? null : new(Certificate, PrivateKey ?? Certificate);

  internal List<string> Addresses(string root) => EndPoints(root).Select(Describe).ToList();

  /// <summary>Where the daemon listens.</summary>
  /// <exception cref="ArgumentException">The listeners or their encryption are invalid.</exception>
  internal EndPoint[] EndPoints(string root)
  {
    var problems = new ConfigProblems();
    var endpoints = CheckEndPoints(root, problems);
    problems.ThrowIfAny();
    return endpoints;
  }

  internal EndPoint[] CheckEndPoints(string root, ConfigProblems problems)
  {
    CheckTransport(problems);
    var endpoints = new List<EndPoint>();
    if (Listen != null)
    {
      foreach (var value in Listen)
        if (TryParseEndPoint(AbsoluteSocket(value, root), out var endpoint, out var error))
          endpoints.Add(endpoint);
        else
          problems.Add($"Listener: {error}");
    }
    else if (Address != null)
    {
      if (!IPAddress.TryParse(Address, out var address))
        problems.Add($"Address: '{Address}' is not an IP address.");
      else if (Port is < 0 or > IPEndPoint.MaxPort)
        problems.Add($"Port: {Port} is not from 0 to {IPEndPoint.MaxPort}.");
      else
        endpoints.Add(new IPEndPoint(address, Port));
    }
    if (Listen == null && UnixSocket != null)
      problems.Check(() => endpoints.Add(new UnixDomainSocketEndPoint(Path.GetFullPath(UnixSocket, root))), "UnixSocket: ");
    if (Listen is { Count: 0 } || Listen == null && Address == null && UnixSocket == null)
      problems.Add("Configure a TCP address or a Unix socket.");
    if (TlsPfx != null && (Certificate != null || PrivateKey != null))
      problems.Add("Choose a PFX or PEM certificate.");
    else if (PrivateKey != null && Certificate == null)
      problems.Add("Supply a certificate with the TLS key.");
    foreach (var endpoint in endpoints)
      if (IsNetwork(endpoint) && Certificate == null && TlsPfx == null && !AllowUnencryptedTcp)
        problems.Add($"{endpoint} is a network address and requires TLS. Supply --tls-certificate and --tls-key or --allow-unencrypted-tcp.");
    EndPoint metrics = null;
    problems.Check(() => metrics = MetricsEndPoint(root));
    if (metrics != null && endpoints.Any(endpoint => InstanceCatalog.Conflict(endpoint, metrics)))
      problems.Add($"{metrics} is a blob listener. Choose another address for the metrics.");
    return [.. endpoints];
  }

  /// <summary>Reports the files that the daemon reads as it starts and that are not there.</summary>
  internal void CheckFiles(string root, ConfigProblems problems)
  {
    problems.CheckFile("TlsPfx", TlsPfx, root);
    problems.CheckFile("Certificate", Certificate, root);
    problems.CheckFile("PrivateKey", PrivateKey, root);
    problems.CheckFile("TlsClientCa", TlsClientCa, root);
    if (!string.IsNullOrWhiteSpace(MetricsListen))
      problems.CheckFile("MetricsTokenFile", MetricsTokenFile, root);
    Backup?.CheckFiles("Backup", root, problems);
    foreach (var (index, pull) in (Pull ?? []).Index())
      pull?.CheckFiles($"Pull {index + 1}", root, problems);
  }

  internal string AccessMode(EndPoint endpoint)
  {
    if (endpoint is UnixDomainSocketEndPoint && UnixPeerLogins)
      return "Unix socket, Linux peer login";
    var transport = endpoint is UnixDomainSocketEndPoint ? "Unix socket" :
        Certificate == null && TlsPfx == null ? "TCP without TLS" : "TLS";
    if (endpoint is IPEndPoint && ClientMode != ZoneTreeBlobClientCertificateMode.None)
      return $"mutual TLS ({TlsClientCertificates}), named accounts";
    return transport + (AllowAnonymousAccess ? ", SCRAM or anonymous" : ", SCRAM");
  }

  /// <summary>
  /// An endpoint: <c>unix:/path</c> for a Unix socket; <c>host:port</c> for TCP, where the host is an IP address
  /// (IPv6 in brackets), <c>localhost</c> or <c>*</c> (every address), and the port defaults to 7800
  /// or, without a default, is required.
  /// </summary>
  public static bool TryParseEndPoint(string text, out EndPoint endpoint, out string error, int? defaultPort = DefaultPort)
  {
    endpoint = null;
    error = null;
    text = text?.Trim() ?? string.Empty;
    if (text.StartsWith("unix:", StringComparison.Ordinal))
    {
      var path = text[5..];
      if (path.Length == 0)
      {
        error = $"'{text}' names no socket path.";
        return false;
      }
      if (!Socket.OSSupportsUnixDomainSockets)
      {
        error = "Unix domain sockets are unavailable on this system. Use a TCP listener.";
        return false;
      }
      path = Path.GetFullPath(path);
      // Reserve the terminating byte of sockaddr_un.sun_path.
      var limit = 107;
      if (Encoding.UTF8.GetByteCount(path) > limit)
      {
        error = $"the Unix socket path '{path}' is longer than {limit} bytes.";
        return false;
      }
      endpoint = new UnixDomainSocketEndPoint(path);
      return true;
    }
    string host;
    var port = defaultPort ?? -1;
    string portText = null;
    if (text.StartsWith('['))
    {
      var close = text.IndexOf(']');
      if (close < 0 || close + 1 < text.Length && text[close + 1] != ':')
      {
        error = $"'{text}' is not [IPv6 address]:port.";
        return false;
      }
      host = text[1..close];
      if (close + 1 < text.Length)
        portText = text[(close + 2)..];
    }
    else
    {
      var colon = text.LastIndexOf(':');
      if (colon >= 0 && text.IndexOf(':') != colon)
      {
        error = $"'{text}': write an IPv6 address in brackets, as [::1]:{defaultPort ?? 9780}.";
        return false;
      }
      host = colon < 0 ? text : text[..colon];
      if (colon >= 0)
        portText = text[(colon + 1)..];
    }
    if (portText != null && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port > IPEndPoint.MaxPort))
    {
      error = $"'{text}' has no port from 0 to 65535.";
      return false;
    }
    if (port < 0)
    {
      error = $"'{text}' names no port.";
      return false;
    }
    IPAddress address;
    if (host == "*")
      address = IPAddress.Any;
    else if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
      address = IPAddress.Loopback;
    else if (!IPAddress.TryParse(host, out address))
    {
      error = $"'{text}': the host is an IP address, localhost or *, or the endpoint is unix:/path.";
      return false;
    }
    endpoint = new IPEndPoint(address, port);
    return true;
  }

  /// <summary>An endpoint as the configuration writes it.</summary>
  public static string Describe(EndPoint endpoint) => endpoint switch
  {
    UnixDomainSocketEndPoint unix => "unix:" + unix,
    _ => endpoint?.ToString(),
  };

  static string AbsoluteSocket(string value, string root) =>
      value?.StartsWith("unix:", StringComparison.Ordinal) == true && value.Length > 5
          ? "unix:" + Path.GetFullPath(value[5..], root) : value;

  internal static DaemonConfig SampleModel(string dataRoot, List<string> endpoints, string certificate, string key)
  {
    List<string> listen = endpoints == null ? [DefaultListen] : [.. endpoints.Select(value => AbsoluteSocket(value, dataRoot))];
    var socket = "unix:" + Path.Combine(dataRoot, "ztblobd.sock");
    if (!listen.Any(s => s.StartsWith("unix:", StringComparison.Ordinal)) && TryParseEndPoint(socket, out _, out _))
      listen.Add(socket);
    if ((certificate == null) != (key == null))
      throw new ArgumentException("Supply both --tls-certificate and --tls-key.");
    // Validate the completed configuration after applying the listener options.
    return new DaemonConfig { Listen = listen, Address = null, Certificate = certificate, PrivateKey = key };
  }
}

internal sealed class DataRoot(string directory)
{
  internal string Root { get; } = Path.GetFullPath(directory);
  internal string Data => Path.Combine(Root, "storage");
  internal const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  internal string Metadata => Path.Combine(Data, BlobMetadata.DirectoryName);
  internal bool IsInitialized => File.Exists(Config) && Directory.Exists(Metadata);
  internal string ConfigFile => Config;
  internal string LockFile => Path.Combine(Root, ".ztblobd.lock");
  internal IEnumerable<string> PrivateFiles => [Config, LockFile];
  string Config => Path.Combine(Root, "ztblobd.json");

  internal DaemonConfig ReadConfig(string file = null) => JsonSerializer.Deserialize(File.ReadAllBytes(file ?? Config), ConfigJson.FileModel)
      ?? throw new InvalidDataException("Empty daemon configuration.");

  internal FileStream Lock()
  {
    if (!Directory.Exists(Root))
      LocalFiles.CreatePrivateDirectory(Root);
    return LocalFiles.OpenPrivateFile(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite);
  }

  internal void RequireNew()
  {
    if (File.Exists(Config) || Path.Exists(Data))
      throw new InvalidOperationException("The selected directory already contains a server.");
  }

  internal async Task InitializeAsync(DaemonConfig options, ZoneTreeBlobUser administrator, CancellationToken token = default)
  {
    await ZoneTreeBlobServer.InitializeAsync(Data, administrator, options.Storage, token);
    WriteConfig(JsonSerializer.SerializeToUtf8Bytes(options, ConfigJson.FileModel));
  }

  void WriteConfig(byte[] bytes)
  {
    var path = Config;
    var pending = path + "." + Guid.NewGuid().ToString("N");
    try
    {
      using (var file = LocalFiles.OpenPrivateFile(pending, FileMode.CreateNew, FileAccess.Write))
      {
        file.Write(bytes);
        file.Flush(true);
      }
      var files = new AbstractFileStream.LocalFileStreamProvider();
      files.MoveFile(pending, path);
      files.SyncDirectory(Root);
    }
    finally { File.Delete(pending); }
  }
}
