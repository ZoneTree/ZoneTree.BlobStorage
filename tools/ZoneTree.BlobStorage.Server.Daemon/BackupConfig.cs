using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>A login on another server, then when to back up and what to keep.</summary>
internal abstract record BackupSettings
{
  public string Directory { get; init; }
  public string Server { get; init; }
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

  internal static readonly (string Flag, bool IsSwitch)[] LoginFlags =
      [("server", false), ("user", false), ("password-file", false), ("tls-root-certificate", false),
      ("tls-client-certificate", false), ("tls-client-key", false), ("allow-unencrypted-tcp", true)];

  internal static readonly string[] LimitFlags = ["keep-last", "keep-daily", "keep-weekly", "maximum-bytes-per-second"];

  /// <summary>Applies the flags of a login on top of the settings there are.</summary>
  protected BackupSettings WithLogin(SettingReader settings) => this with
  {
    Server = settings["server"] ?? Server,
    User = settings["user"] ?? User,
    PasswordFile = settings["password-file"] ?? PasswordFile,
    TlsRootCertificate = settings["tls-root-certificate"] ?? TlsRootCertificate,
    TlsClientCertificate = settings["tls-client-certificate"] ?? TlsClientCertificate,
    TlsClientKey = settings["tls-client-key"] ?? TlsClientKey,
    AllowUnencryptedTcp = settings.Switch("allow-unencrypted-tcp", AllowUnencryptedTcp)
  };

  protected BackupSettings WithLimits(SettingReader settings)
  {
    int? Count(string name, int? current) => settings.Read(name, current, static text => SettingReader.Whole(text));
    return this with
    {
      KeepLast = Count("keep-last", KeepLast),
      KeepDaily = Count("keep-daily", KeepDaily),
      KeepWeekly = Count("keep-weekly", KeepWeekly),
      MaximumBytesPerSecond = settings.Read("maximum-bytes-per-second", MaximumBytesPerSecond, Cli.ParseSize)
    };
  }

  /// <summary>Checks the login without reading a file it names.</summary>
  protected void CheckLogin(ConfigProblems problems)
  {
    problems.Check(() => ParseServer(Server));
    if (TlsClientKey != null && TlsClientCertificate == null)
      problems.Add("The backup client key needs a client certificate.");
    if (AllowUnencryptedTcp && (TlsRootCertificate != null || TlsClientCertificate != null))
      problems.Add("Backups over unencrypted TCP cannot use TLS certificates.");
  }

  /// <summary>Reports the files of the login that are not there.</summary>
  /// <param name="name">What the settings are called in the configuration.</param>
  /// <param name="root">The directory that relative paths start from.</param>
  /// <param name="problems">Takes them.</param>
  internal void CheckFiles(string name, string root, ConfigProblems problems)
  {
    problems.CheckFile($"{name}: PasswordFile", PasswordFile, root);
    problems.CheckFile($"{name}: TlsRootCertificate", TlsRootCertificate, root);
    problems.CheckFile($"{name}: TlsClientCertificate", TlsClientCertificate, root);
    problems.CheckFile($"{name}: TlsClientKey", TlsClientKey, root);
  }

  internal BlobBackupOptions Options(BlobBackupLocation location) => new()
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

  /// <summary>Loads the password and the certificates of the login.</summary>
  /// <param name="root">The directory that relative paths start from.</param>
  /// <param name="password">Supplies a password that no file does; null for none.</param>
  protected ZoneTreeBlobClientOptions OpenServer(string root, Func<string> password)
  {
    var (host, port, socket) = ParseServer(Server);
    var secret = PasswordFile != null ? Daemon.PasswordFile.Read(Path.GetFullPath(PasswordFile, root)) : password();
    if (secret != null && !Daemon.PasswordFile.IsValid(secret))
      throw new ArgumentException("The backup password needs a single line that is not empty.");
    if (secret == null && TlsClientCertificate == null && socket == null)
      throw new ArgumentException("The backup server needs a password file or a client certificate.");
    X509Certificate2 authority = null;
    try
    {
      authority = TlsRootCertificate == null ? null
          : X509Certificate2.CreateFromPem(File.ReadAllText(Path.GetFullPath(TlsRootCertificate, root)));
      return new ZoneTreeBlobClientOptions
      {
        Host = host ?? "localhost",
        Port = port,
        UnixSocket = socket,
        UserName = User,
        Password = secret,
        AllowUnencryptedTcp = AllowUnencryptedTcp,
        TlsRootCertificate = authority,
        TlsClientCertificate = TlsClientCertificate == null ? null
            : PemCertificate.Load(Path.GetFullPath(TlsClientCertificate, root), Path.GetFullPath(TlsClientKey ?? TlsClientCertificate, root))
      };
    }
    catch
    {
      authority?.Dispose();
      throw;
    }
  }
}

/// <summary>Where the daemon backs up to: a directory, or a container of another server.</summary>
internal sealed record BackupConfig : BackupSettings
{
  public string Container { get; init; }

  internal static readonly (string Flag, bool IsSwitch)[] LocationFlags = [LoginFlags[0], ("container", false), .. LoginFlags[1..]];

  internal static readonly string[] ScheduleFlags = ["interval", .. LimitFlags];

  /// <summary>Whether it names a place. Without one, backups go to the data directory.</summary>
  internal bool HasLocation => Directory != null || Server != null;

  /// <summary>Applies the flags of a location on top of the settings there are. A flag for one kind of place replaces the other kind.</summary>
  internal BackupConfig WithLocation(string directory, SettingReader settings)
  {
    var current = directory != null ? new BackupConfig
    {
      Interval = Interval, KeepLast = KeepLast, KeepDaily = KeepDaily, KeepWeekly = KeepWeekly, MaximumBytesPerSecond = MaximumBytesPerSecond
    } : this;
    return (BackupConfig)current.WithLogin(settings) with
    {
      Directory = directory ?? (settings["server"] != null ? null : current.Directory),
      Container = settings["container"] ?? current.Container
    };
  }

  internal BackupConfig WithSchedule(SettingReader settings) => (BackupConfig)WithLimits(settings) with
  {
    Interval = settings.Read("interval", Interval, static text => Cli.Time(text))
  };

  /// <summary>Checks the settings without reading a file they name.</summary>
  internal void Validate()
  {
    var problems = new ConfigProblems();
    problems.Check(Options(null).Checks());
    if (Directory != null && string.IsNullOrWhiteSpace(Directory))
      problems.Add("The backup directory is empty.");
    if (Directory != null && Server != null)
      problems.Add("Back up to a directory or to a server, not to both.");
    else if (Server == null)
    {
      if (Container != null || User != null || PasswordFile != null || TlsRootCertificate != null || TlsClientCertificate != null ||
          TlsClientKey != null || AllowUnencryptedTcp)
        problems.Add("The backup container, login and TLS settings need a backup server.");
    }
    else
    {
      CheckLogin(problems);
      if (string.IsNullOrWhiteSpace(Container) || string.IsNullOrWhiteSpace(User))
        problems.Add("A backup server needs a container and a user.");
    }
    problems.ThrowIfAny();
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
    var server = OpenServer(root, password);
    return new(Options(BlobBackupLocation.OnServer(server, Container)), server);
  }
}

/// <summary>Another server to back up into a directory here.</summary>
internal sealed record PullConfig : BackupSettings
{
  internal PullConfig WithFlags(SettingReader settings) => (PullConfig)((PullConfig)WithLogin(settings)).WithLimits(settings) with
  {
    Directory = settings["directory"] ?? Directory
  };

  /// <summary>Checks the settings without reading a file they name.</summary>
  /// <param name="scheduled">Whether the daemon runs it, which takes an interval.</param>
  internal void Validate(bool scheduled)
  {
    var problems = new ConfigProblems();
    if (string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(User) || string.IsNullOrWhiteSpace(Directory))
      problems.Add("Pulling backups needs a server, a user and a directory.");
    if (!string.IsNullOrWhiteSpace(Server))
      CheckLogin(problems);
    if (scheduled && Interval == null)
      problems.Add("Each server in Pull needs an Interval.");
    problems.Check(Options(null).Checks());
    problems.ThrowIfAny();
  }

  /// <summary>Loads the password and the certificates. The caller disposes the result once nothing uses the server any more.</summary>
  internal BackupAccess Open(string root, Func<string> password)
      => new(Options(BlobBackupLocation.InDirectory(Path.GetFullPath(Directory, root))), OpenServer(root, password));
}

/// <summary>The options of backups and the server they need, with its certificates.</summary>
internal sealed class BackupAccess(BlobBackupOptions options, ZoneTreeBlobClientOptions server = null) : IDisposable
{
  internal BlobBackupOptions Options => options;
  internal ZoneTreeBlobClientOptions Server => server;

  public void Dispose()
  {
    server?.TlsRootCertificate?.Dispose();
    server?.TlsClientCertificate?.Dispose();
  }
}
