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

  internal void ValidateTransport()
  {
    ArgumentOutOfRangeException.ThrowIfNegative(DrainTimeoutSeconds);
    ZoneTreeBlobServer.ValidateAccess(AllowUnencryptedTcp, AllowAnonymousAccess, AllowAnonymousContainerCreation,
        Certificate != null || TlsPfx != null, ClientMode);
    if (ClientMode != ZoneTreeBlobClientCertificateMode.None && Certificate == null && TlsPfx == null)
      throw new ArgumentException("Client certificates require a TLS server certificate.");
    if (ClientMode == ZoneTreeBlobClientCertificateMode.None && TlsClientCa != null)
      throw new ArgumentException("--tls-client-ca requires --tls-client-certificates verify-ca or verify-full.");
    if (ClientMode != ZoneTreeBlobClientCertificateMode.None && string.IsNullOrWhiteSpace(TlsClientCa))
      throw new ArgumentException("Supply --tls-client-ca with the trusted client authorities.");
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

  internal EndPoint[] EndPoints(string root)
  {
    ValidateTransport();
    var endpoints = new List<EndPoint>();
    if (Listen != null)
    {
      foreach (var value in Listen)
      {
        if (!TryParseEndPoint(AbsoluteSocket(value, root), out var endpoint, out var error))
          throw new ArgumentException(error);
        endpoints.Add(endpoint);
      }
    }
    else if (Address != null)
      endpoints.Add(new IPEndPoint(IPAddress.Parse(Address), Port));
    if (Listen == null && UnixSocket != null)
      endpoints.Add(new UnixDomainSocketEndPoint(Path.GetFullPath(UnixSocket, root)));
    if (endpoints.Count == 0)
      throw new InvalidDataException("Configure a TCP address or a Unix socket.");
    if (TlsPfx != null && (Certificate != null || PrivateKey != null))
      throw new ArgumentException("Choose a PFX or PEM certificate.");
    if (PrivateKey != null && Certificate == null)
      throw new ArgumentException("Supply a certificate with the TLS key.");
    foreach (var endpoint in endpoints)
      if (IsNetwork(endpoint) && Certificate == null && TlsPfx == null && !AllowUnencryptedTcp)
        throw new ArgumentException($"{endpoint} is a network address and requires TLS. Supply --tls-certificate and --tls-key or --allow-unencrypted-tcp.");
    if (MetricsEndPoint(root) is { } metrics && endpoints.Any(endpoint => InstanceCatalog.Conflict(endpoint, metrics)))
      throw new ArgumentException($"{metrics} is a blob listener. Choose another address for the metrics.");
    return [.. endpoints];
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
    Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return new FileStream(LockFile, new FileStreamOptions
    {
      Mode = FileMode.OpenOrCreate,
      Access = FileAccess.ReadWrite,
      Share = FileShare.None,
      UnixCreateMode = PrivateMode
    });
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
      using (var file = new FileStream(pending, new FileStreamOptions
      {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
      }))
      {
        file.Write(bytes);
        file.Flush(true);
      }
      File.Move(pending, path);
      new AbstractFileStream.LocalFileStreamProvider().SyncDirectory(Root);
    }
    finally { File.Delete(pending); }
  }
}
