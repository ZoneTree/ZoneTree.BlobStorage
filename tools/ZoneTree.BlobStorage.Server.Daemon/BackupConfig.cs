using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Where the daemon backs up to: a directory, or a container of another server. Then when, and what it keeps.</summary>
internal sealed record BackupConfig
{
  public string Directory { get; init; }
  public string Server { get; init; }
  public string Container { get; init; }
  public string User { get; init; }
  public string PasswordFile { get; init; }
  public string TlsRootCertificate { get; init; }
  public string TlsClientCertificate { get; init; }
  public string TlsClientKey { get; init; }
  public bool AllowUnencryptedTcp { get; init; }
  public TimeSpan? Interval { get; init; }
  public int? KeepLast { get; init; }
  public int? KeepDaily { get; init; }
  public int? KeepWeekly { get; init; }
  // Zero for no limit.
  public long MaximumBytesPerSecond { get; init; }

  internal static readonly (string Flag, bool IsSwitch)[] LocationFlags =
      [("server", false), ("container", false), ("user", false), ("password-file", false), ("tls-root-certificate", false),
      ("tls-client-certificate", false), ("tls-client-key", false), ("allow-unencrypted-tcp", true)];

  internal static readonly string[] ScheduleFlags = ["interval", "keep-last", "keep-daily", "keep-weekly", "maximum-bytes-per-second"];

  /// <summary>Whether it names a place. Without one, backups go to the data directory.</summary>
  internal bool HasLocation => Directory != null || Server != null;

  /// <summary>Applies the flags of a location on top of the settings there are. A flag for one kind of place replaces the other kind.</summary>
  internal BackupConfig WithLocation(string directory, Func<string, string> setting)
  {
    var server = setting("server");
    if (directory != null && server != null)
      throw new ArgumentException("Back up to a directory or to a server, not to both.");
    var current = directory != null ? new BackupConfig
    {
      Interval = Interval, KeepLast = KeepLast, KeepDaily = KeepDaily, KeepWeekly = KeepWeekly, MaximumBytesPerSecond = MaximumBytesPerSecond
    } : this;
    return current with
    {
      Directory = directory ?? (server != null ? null : current.Directory),
      Server = server ?? current.Server,
      Container = setting("container") ?? current.Container,
      User = setting("user") ?? current.User,
      PasswordFile = setting("password-file") ?? current.PasswordFile,
      TlsRootCertificate = setting("tls-root-certificate") ?? current.TlsRootCertificate,
      TlsClientCertificate = setting("tls-client-certificate") ?? current.TlsClientCertificate,
      TlsClientKey = setting("tls-client-key") ?? current.TlsClientKey,
      AllowUnencryptedTcp = setting("allow-unencrypted-tcp") is { } allow ? bool.Parse(allow) : current.AllowUnencryptedTcp
    };
  }

  internal BackupConfig WithSchedule(Func<string, string> setting)
  {
    int? Count(string name, int? current) => setting(name) is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : current;
    return this with
    {
      Interval = setting("interval") is { } interval ? Cli.Time(interval) : Interval,
      KeepLast = Count("keep-last", KeepLast),
      KeepDaily = Count("keep-daily", KeepDaily),
      KeepWeekly = Count("keep-weekly", KeepWeekly),
      MaximumBytesPerSecond = setting("maximum-bytes-per-second") is { } rate ? Cli.ParseSize(rate) : MaximumBytesPerSecond
    };
  }

  /// <summary>Checks the settings without reading a file they name.</summary>
  internal void Validate()
  {
    if (Directory != null && Server != null)
      throw new ArgumentException("Back up to a directory or to a server, not to both.");
    if (Directory != null && string.IsNullOrWhiteSpace(Directory))
      throw new ArgumentException("The backup directory is empty.");
    if (Server == null)
    {
      if (Container != null || User != null || PasswordFile != null || TlsRootCertificate != null || TlsClientCertificate != null ||
          TlsClientKey != null || AllowUnencryptedTcp)
        throw new ArgumentException("The backup container, login and TLS settings need a backup server.");
    }
    else
    {
      ParseServer(Server);
      if (string.IsNullOrWhiteSpace(Container) || string.IsNullOrWhiteSpace(User))
        throw new ArgumentException("A backup server needs a container and a user.");
      if (TlsClientKey != null && TlsClientCertificate == null)
        throw new ArgumentException("The backup client key needs a client certificate.");
      if (AllowUnencryptedTcp && (TlsRootCertificate != null || TlsClientCertificate != null))
        throw new ArgumentException("Backups over unencrypted TCP cannot use TLS certificates.");
    }
    Options(null).Validate();
  }

  BlobBackupOptions Options(BlobBackupLocation location) => new()
  {
    Location = location,
    Interval = Interval,
    KeepLast = KeepLast,
    KeepDaily = KeepDaily,
    KeepWeekly = KeepWeekly,
    MaximumBytesPerSecond = MaximumBytesPerSecond == 0 ? null : MaximumBytesPerSecond
  };

  /// <summary>Splits <c>host</c>, <c>host:port</c>, <c>[IPv6]:port</c> or <c>unix:/path</c>. The port defaults to 7800.</summary>
  internal static (string Host, int Port, string Socket) ParseServer(string text)
  {
    if (text.StartsWith("unix:/", StringComparison.Ordinal))
      return (null, 0, text[5..]);
    var isBracketed = text.StartsWith('[');
    var close = isBracketed ? text.IndexOf(']') : -1;
    var colon = isBracketed ? close + 1 : text.IndexOf(':');
    var host = isBracketed ? close > 0 ? text[1..close] : "" : colon < 0 ? text : text[..colon];
    var port = DaemonConfig.DefaultPort;
    if (Uri.CheckHostName(host) == UriHostNameType.Unknown || colon >= 0 && colon < text.Length &&
        (text[colon] != ':' || !int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is 0 or > 65535))
      throw new ArgumentException($"'{text}' is not a server such as backup.example.com:7800, [::1]:7800 or unix:/run/ztblobd.sock.");
    return (host, port, null);
  }

  /// <summary>Loads the password and the certificates. The caller disposes the result once nothing uses the location any more.</summary>
  /// <param name="root">The directory that relative paths start from.</param>
  /// <param name="password">Supplies a password that no file does; null for none.</param>
  internal BackupAccess Open(string root, Func<string> password)
  {
    Validate();
    if (Directory != null)
      return new(Options(BlobBackupLocation.InDirectory(Path.GetFullPath(Directory, root))));
    if (Server == null)
      return new(Options(null));
    var (host, port, socket) = ParseServer(Server);
    var secret = PasswordFile != null ? File.ReadAllText(Path.GetFullPath(PasswordFile, root)).TrimEnd('\r', '\n') : password();
    if (secret != null && (secret.Length == 0 || secret.Contains('\n') || secret.Contains('\r')))
      throw new ArgumentException("The backup password needs a single line that is not empty.");
    if (secret == null && TlsClientCertificate == null && socket == null)
      throw new ArgumentException("The backup server needs a password file or a client certificate.");
    X509Certificate2 authority = null;
    X509Certificate2 certificate = null;
    try
    {
      authority = TlsRootCertificate == null ? null
          : X509Certificate2.CreateFromPem(File.ReadAllText(Path.GetFullPath(TlsRootCertificate, root)));
      certificate = TlsClientCertificate == null ? null
          : X509Certificate2.CreateFromPemFile(Path.GetFullPath(TlsClientCertificate, root), Path.GetFullPath(TlsClientKey ?? TlsClientCertificate, root));
      return new(Options(BlobBackupLocation.OnServer(new ZoneTreeBlobClientOptions
      {
        Host = host ?? "localhost",
        Port = port,
        UnixSocket = socket,
        UserName = User,
        Password = secret,
        AllowUnencryptedTcp = AllowUnencryptedTcp,
        TlsRootCertificate = authority,
        TlsClientCertificate = certificate
      }, Container)), authority, certificate);
    }
    catch
    {
      authority?.Dispose();
      certificate?.Dispose();
      throw;
    }
  }
}

/// <summary>The options of backups, with the certificates that their location uses.</summary>
internal sealed class BackupAccess(BlobBackupOptions options, params X509Certificate2[] certificates) : IDisposable
{
  internal BlobBackupOptions Options => options;

  public void Dispose()
  {
    foreach (var certificate in certificates)
      certificate?.Dispose();
  }
}
