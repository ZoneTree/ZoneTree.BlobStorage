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
[JsonSerializable(typeof(Login[]))]
internal partial class ConfigJson : JsonSerializerContext;

internal sealed record Login(string Name, byte[] Salt, int Iterations, byte[] StoredKey, byte[] ServerKey, bool Admin, bool CanCreate)
{
  internal static Login From(ZoneTreeBlobUser user) => new(user.Name, user.Salt.ToArray(), user.Iterations,
      user.StoredKey.ToArray(), user.ServerKey.ToArray(), user.IsAdmin, user.CanCreate);

  internal ZoneTreeBlobUser User() => ZoneTreeBlobUser.FromCredential(Name, Salt, Iterations, StoredKey, ServerKey, Admin, CanCreate);
}

internal sealed record DaemonConfig
{
  internal const string SchemaUrl = "https://raw.githubusercontent.com/ZoneTree/ZoneTree.BlobStorage/main/schemas/ztblobd.schema.json";
  internal const int DefaultPort = 7800;
  internal const string DefaultListen = "127.0.0.1:7800";
  public List<string> Listen { get; init; }
  // Existing roots can still use the original single-address settings.
  public string Address { get; init; } = "127.0.0.1";
  public int Port { get; init; } = 7800;
  public string UnixSocket { get; init; }
  [JsonPropertyName("$schema")]
  public string Schema { get; init; } = SchemaUrl;
  public string TlsPfx { get; init; }
  public string Certificate { get; init; }
  public string PrivateKey { get; init; }
  public int MaxConnections { get; init; } = 1024;
  public int MaxUploadsPerConnection { get; init; } = 128;
  public BlobStorageOptions Storage { get; init; } = new();

  internal sealed record Pem(string Certificate, string Key);
  internal Pem Tls => Certificate == null ? null : new(Certificate, PrivateKey ?? Certificate);

  internal List<string> Addresses(string root) => EndPoints(root).Select(Describe).ToList();

  internal EndPoint[] EndPoints(string root)
  {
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
      if (ExposureError(endpoint, Certificate != null || TlsPfx != null) is { } problem)
        throw new ArgumentException(problem);
    return [.. endpoints];
  }

  internal static string ExposureError(EndPoint endpoint, bool tls) =>
      endpoint is IPEndPoint ip && !IPAddress.IsLoopback(ip.Address) && !tls
          ? $"{endpoint} is a network address and requires TLS. Supply --tls-certificate and --tls-key."
          : null;

  /// <summary>
  /// An endpoint: <c>unix:/path</c> for a Unix socket; <c>host:port</c> for TCP, where the host is an IP address
  /// (IPv6 in brackets), <c>localhost</c> or <c>*</c> (every address), and the port defaults to 7800.
  /// </summary>
  public static bool TryParseEndPoint(string text, out EndPoint endpoint, out string error)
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
    var port = DefaultPort;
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
        error = $"'{text}': write an IPv6 address in brackets, as [::1]:{DefaultPort}.";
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
    var model = new DaemonConfig { Listen = listen, Address = null, Certificate = certificate, PrivateKey = key };
    model.EndPoints(dataRoot);
    return model;
  }
}

internal sealed class DataRoot(string directory)
{
  internal string Root { get; } = Path.GetFullPath(directory);
  internal string Data => Path.Combine(Root, "storage");
  internal const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  internal bool IsInitialized => File.Exists(Config) && File.Exists(Accounts);
  internal string ConfigFile => Config;
  internal string LockFile => Path.Combine(Root, ".ztblobd.lock");
  internal IEnumerable<string> PrivateFiles => [Config, Accounts, LockFile];
  string Config => Path.Combine(Root, "ztblobd.json");
  string Accounts => Path.Combine(Root, "users.json");

  internal DaemonConfig ReadConfig(string file = null) => JsonSerializer.Deserialize(File.ReadAllBytes(file ?? Config), ConfigJson.Default.DaemonConfig)
      ?? throw new InvalidDataException("Empty daemon configuration.");

  internal Login[] ReadUsers() => JsonSerializer.Deserialize(File.ReadAllBytes(Accounts), ConfigJson.Default.LoginArray)
      ?? throw new InvalidDataException("Empty login file.");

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
    if (File.Exists(Config) || File.Exists(Accounts) || Path.Exists(Data))
      throw new InvalidOperationException("The selected directory already contains a server.");
  }

  internal void Initialize(DaemonConfig options, Login administrator)
  {
    Write(Config, JsonSerializer.SerializeToUtf8Bytes(options, ConfigJson.Default.DaemonConfig), false);
    SaveUsers([administrator], false);
    Directory.CreateDirectory(Data);
  }

  internal void SaveUsers(Login[] users, bool replace = true)
      => Write(Accounts, JsonSerializer.SerializeToUtf8Bytes(users, ConfigJson.Default.LoginArray), replace);

  void Write(string path, byte[] bytes, bool replace)
  {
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
      File.Move(pending, path, overwrite: replace);
      new AbstractFileStream.LocalFileStreamProvider().SyncDirectory(Root);
    }
    finally { File.Delete(pending); }
  }
}
