using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ZoneTree.BlobStorage.Client;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  static bool Online(string command, string action) =>
      command is "drain" or "backup" or "sync-wal" or "checkpoint" or "compact" or "maintenance" || command == "user" && action != null;

  static IEnumerable<(string Flag, bool IsSwitch, bool IsList)> LocalOptions(string command, string action)
  {
    if (command == "backup" && action == "pull")
    {
      foreach (var flag in PullFlags())
        yield return flag;
      yield break;
    }
    yield return ("data", false, false);
    yield return ("no-color", true, false);
    if (command is "run" or "user" || Online(command, action))
      yield return ("config", false, false);
    if (command != "run")
      yield return ("admin-password-file", false, false);
    if (command is "init" or "restore" || Online(command, action))
      yield return ("admin", false, false);
    if (Online(command, action))
    {
      yield return ("tcp", true, false);
      yield return ("tls-client-certificate", false, false);
      yield return ("tls-client-key", false, false);
      yield return ("tls-root-certificate", false, false);
      yield return ("certificate-login", true, false);
    }
    if (command == "drain")
      yield return ("timeout", false, false);
    if (command is "run" or "init" or "restore")
    {
      yield return ("listen", false, true);
      foreach (var flag in StorageFlags)
        yield return ("storage-" + flag, false, false);
      foreach (var option in EngineSettings(new()))
        yield return ("storage-" + option.Flag, false, false);
      yield return ("backup-directory", false, false);
      foreach (var (flag, isSwitch) in BackupConfig.LocationFlags)
        yield return ("backup-" + flag, isSwitch, false);
      foreach (var flag in BackupConfig.ScheduleFlags)
        yield return ("backup-" + flag, false, false);
      yield return ("tls-pfx", false, false);
      yield return ("tls-client-certificates", false, false);
      yield return ("tls-client-ca", false, false);
      yield return ("unix-peer-logins", true, false);
      yield return ("allow-unencrypted-tcp", true, false);
      yield return ("allow-anonymous-access", true, false);
      yield return ("allow-anonymous-container-creation", true, false);
      yield return ("drain-timeout", false, false);
      yield return ("metrics-listen", false, false);
      yield return ("metrics-token-file", false, false);
      yield return ("metrics-containers", true, false);
      foreach (var flag in new[] { "port", "unix", "tls-certificate", "tls-key", "max-connections", "max-concurrent-handlers", "max-uploads-per-connection" })
        yield return (flag, false, false);
    }
    if (command == "user")
    {
      yield return ("user", false, false);
      if (action is null or "create" or "permissions")
      {
        yield return ("create-containers", true, false);
        yield return ("back-up", true, false);
      }
      if (action is "create" or "permissions")
        yield return ("administrator", true, false);
      if (action == "create")
        yield return ("certificate-only", true, false);
      if (action is "create" or "password")
        yield return ("password-file", false, false);
    }
    if (command == "compact")
    {
      yield return ("metadata-only", true, false);
      yield return ("volumes-only", true, false);
    }
    if (command == "checkpoint")
      yield return ("wait", true, false);
    if (command == "maintenance" && action == "merge-bottom")
    {
      yield return ("from", false, false);
      yield return ("to", false, false);
    }
    if (command is "restore" or "backup")
    {
      yield return ("name", false, false);
      foreach (var flag in SourceFlags())
        yield return flag;
    }
    if (command == "backup" && action == null)
      yield return ("take-over", true, false);
    if (command == "backup" && action == "verify")
      yield return ("remove-damaged", true, false);
  }

  static async Task<int> UserServiceAsync(string command, string[] args, CliTerminal ui)
  {
    if (command is not ("install" or "start" or "stop" or "restart" or "status" or "uninstall"))
      return ui.Failure(command, "This operation requires a system service.", 2);
    if (!OperatingSystem.IsLinux())
      return ui.Failure(command, "--user-service requires Linux with systemd. Install a service of the system, or use ztblobd run.", 2);
    List<(string, bool, bool)> known = [("name", false, false), ("user-service", true, false), ("no-color", true, false)];
    if (command == "install")
      known.Add(("data", false, false));
    if (!TryParseFlags(args, known, out var flags, out var error, false))
      return ui.Failure(command, error, 2);
    if (flags.ContainsKey("help"))
      return ui.Help(command);
    var data = flags.GetValueOrDefault("data")?.Single();
    if (command == "install" && string.IsNullOrWhiteSpace(data))
      return ui.Failure(command, "Supply --data for a user service.", 2);
    try { return await Service.RunAsync(command, flags.GetValueOrDefault("name")?.Single() ?? "default", data); }
    catch (Exception errorDetails) { return ui.Failure(command, errorDetails.Message); }
  }

  static async Task<int> LocalAsync(string command, Dictionary<string, List<string>> flags, Func<string, string> env,
      CancellationToken token, CliTerminal ui, string action, string target, Action ready)
  {
    string Get(string flag) => flags.GetValueOrDefault(flag)?.Single();
    string Required(string flag) => !string.IsNullOrWhiteSpace(Get(flag)) ? Get(flag) : throw new ArgumentException($"Missing --{flag}.");
    string Password(string user, bool newPassword = false)
    {
      var password = Get(newPassword ? "password-file" : "admin-password-file") is { } path
          ? PasswordFile.Read(path)
          : env(newPassword ? "ZTBLOBD_USER_PASSWORD" : "ZTBLOBD_ADMIN_PASSWORD");
      if (password == null)
        password = !newPassword && Online(command, action) && !Console.IsInputRedirected
            ? Prompt($"Administrator password for {user}: ") : ReadPassword($"Password for {user}: ");
      if (!PasswordFile.IsValid(password))
        throw new ArgumentException("Supply a single non-empty password line.");
      return password;
    }

    try
    {
      if (command == "backup")
      {
        if (action == "pull")
        {
          await PullBackupAsync(Get, env, ui, token);
          return 0;
        }
        ValidateBackupAction(action, flags);
        if (NamesSource(flags))
        {
          using var source = OpenSource(flags, env);
          await ReadBackupsAsync(source.Options.Location, action, Get, ui, token);
          return 0;
        }
      }
      var file = command is "run" or "user" || Online(command, action) ? Get("config") ?? env("ZTBLOBD_CONFIG") : null;
      var directory = Get("data") ?? env("ZTBLOBD_DATA_ROOT") ?? (file == null ? null : Path.GetDirectoryName(Path.GetFullPath(file)));
      if (directory == null && command == "run" && File.Exists("ztblobd.json"))
        directory = ".";
      if (string.IsNullOrWhiteSpace(directory))
        return ui.Failure(command, "Supply --data or set ZTBLOBD_DATA_ROOT.", 2);
      var root = new DataRoot(directory);
      var admin = Get("admin") ?? "admin";
      if (Online(command, action))
      {
        var name = target ?? Get("user");
        if (command == "maintenance" && action is not ("status" or "merge" or "merge-bottom" or "merge-all" or "wait" or "cancel"))
          throw new ArgumentException("Expected maintenance status, merge, merge-bottom, merge-all, wait or cancel.");
        if (command == "user")
        {
          if (target != null && flags.ContainsKey("user"))
            throw new ArgumentException("Supply the account name only once.");
          ValidateUserAction(action, name, flags);
        }
        var metadataOnly = bool.Parse(Get("metadata-only") ?? "false");
        var volumesOnly = bool.Parse(Get("volumes-only") ?? "false");
        if (metadataOnly && volumesOnly)
          throw new ArgumentException("Choose either --metadata-only or --volumes-only.");
        var config = Configure(root, root.ReadConfig(file), flags, env);
        var cert = Get("tls-client-certificate") ?? env("ZTBLOBD_TLS_CLIENT_CERTIFICATE");
        var key = Get("tls-client-key") ?? env("ZTBLOBD_TLS_CLIENT_KEY");
        var ca = Get("tls-root-certificate") ?? env("ZTBLOBD_TLS_ROOT_CERTIFICATE");
        var certificateLogin = bool.Parse(Get("certificate-login") ?? "false");
        if (cert == null && (key != null || certificateLogin))
          throw new ArgumentException("Supply --tls-client-certificate.");
        if (certificateLogin && Get("admin-password-file") != null)
          throw new ArgumentException("Certificate-only login does not use a password.");
        using var clientCertificate = cert == null ? null : PemCertificate.Load(cert, key ?? cert);
        using var serverRoot = ca == null ? null : X509Certificate2.CreateFromPem(File.ReadAllText(ca));
        var address = ServerAddress.Of(config, root.Root, tcpOnly: cert != null || ca != null || bool.Parse(Get("tcp") ?? "false"));
        if (address.PeerLogin && Get("admin") == null)
          admin = Environment.UserName;
        await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
        {
          Host = address.Host,
          Port = address.Port,
          UnixSocket = address.Socket,
          AllowUnencryptedTcp = address.AllowUnencryptedTcp,
          UseTls = address.UseTls,
          TlsClientCertificate = clientCertificate,
          TlsRootCertificate = serverRoot,
          UserName = admin,
          Password = address.PeerLogin || certificateLogin ? null : Password(admin)
        }, token);
        if (command == "drain")
        {
          TimeSpan? timeout = Get("timeout") is { } seconds ? TimeSpan.FromSeconds(int.Parse(seconds)) : null;
          var interrupted = await client.DrainAsync(timeout, token);
          ui.Done($"Drained server. Interrupted {interrupted} busy connection(s).");
          return 0;
        }
        if (command == "sync-wal")
        {
          await client.SyncWalAsync(token);
          ui.Done("Synced the shared write-ahead log");
          return 0;
        }
        if (command == "compact")
        {
          if (metadataOnly)
            await client.Maintenance.CompactMetadataAsync(token);
          else if (volumesOnly)
            await client.Maintenance.CompactVolumesAsync(token);
          else
            await client.Maintenance.CompactAsync(token);
          ui.Done(metadataOnly ? "Metadata compaction completed" : volumesOnly ? "Volume compaction completed" : "Database compaction completed");
          return 0;
        }
        if (command is "maintenance" or "checkpoint")
        {
          await ManageMetadataAsync(client.Maintenance, command == "maintenance" ? action : command, Get, ui, token);
          return 0;
        }
        if (command == "user")
        {
          await ManageUserAsync(client, action, name, flags, () => Password(name, newPassword: true), token);
          if (action != "list")
            ui.Done($"User {action} completed for {name}");
          return 0;
        }
        await ManageBackupsAsync(client.Backups, action, Get, ui, token);
        return 0;
      }

      using var ownership = root.Lock();
      if (command is "init" or "restore")
      {
        root.RequireNew();
        var config = Configure(root, null, flags, env, command);
        using var check = Certificate(root, config, env);
        using var roots = new ClientAuthorities(root, config);
        var administrator = ZoneTreeBlobUser.Create(admin, Password(admin), isAdmin: true);
        if (command == "restore")
        {
          using var source = OpenSource(flags, env);
          var backup = await source.Options.Location.RestoreAsync(Get("name"), root.Data, config.Storage, token);
          ui.Done($"Restored backup {backup.Name} with {FormatSize(backup.Size)}");
        }
        await root.InitializeAsync(config, administrator, token);
        ui.Done($"Initialized {root.Root} for {admin}");
        ui.Command("Run", $"{Executable} run --data {Quote(root.Root)}");
        return 0;
      }
      if (command == "user")
      {
        var name = Required("user");
        // An embedded store may have no daemon configuration.
        var existing = file != null || File.Exists(root.ConfigFile) ? root.ReadConfig(file) : new DaemonConfig();
        var config = Configure(root, existing, flags, env);
        using var metadata = await BlobMetadata.OpenAsync(root.Data, requireExisting: true, storage: config.Storage).ConfigureAwait(false);
        await BlobUsers.ResetOfflineAsync(metadata, name, Password(name),
            Get("create-containers") is { } create ? bool.Parse(create) : null, Get("back-up") is { } backUp ? bool.Parse(backUp) : null);
        ui.Done($"Updated {name}");
        return 0;
      }
      var settings = Configure(root, root.ReadConfig(file), flags, env, command);
      await ServeAsync(root, settings, env, ui, ready, token);
      return 0;
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { return 0; }
    catch (Exception error)
    {
      return ui.Failure(command, MessageOf(error), error is ArgumentException or FormatException or JsonException or OverflowException ? 2 : 1);
    }
  }

  /// <summary>Applies the flags and the environment on top of the settings there are, and checks the result.</summary>
  /// <param name="root">The data directory.</param>
  /// <param name="existing">The settings of the file; null for a new server.</param>
  /// <param name="flags">The flags of the command.</param>
  /// <param name="env">Reads an environment variable.</param>
  /// <param name="command">The command, if it needs more than an address: run, init or restore.</param>
  /// <exception cref="ArgumentException">Settings are invalid. The message has a line for each problem.</exception>
  static DaemonConfig Configure(DataRoot root, DaemonConfig existing, Dictionary<string, List<string>> flags, Func<string, string> env,
      string command = null)
  {
    var problems = new ConfigProblems();
    var settings = new SettingReader(name => flags.GetValueOrDefault(name)?.Single() ??
        env("ZTBLOBD_" + name.Replace('-', '_').ToUpperInvariant()), problems);
    var listen = flags.GetValueOrDefault("listen") ?? env("ZTBLOBD_LISTEN")?.Split(',', StringSplitOptions.TrimEntries).ToList();
    var pfx = settings["tls-pfx"];
    var key = settings["tls-key"];
    var cert = settings["tls-certificate"];
    if (cert != null && pfx != null)
      problems.Add("Choose a PFX or PEM certificate.");
    if (key != null && cert == null)
      problems.Add("--tls-key requires --tls-certificate.");
    var config = existing ?? new DaemonConfig();
    if (flags.ContainsKey("port") || flags.ContainsKey("unix"))
    {
      if (flags.ContainsKey("listen"))
        problems.Add("Choose --listen or --port and --unix.");
      listen = null;
    }
    if (listen != null)
    {
      if (existing == null && pfx == null)
      {
        config = DaemonConfig.SampleModel(root.Root, listen, null, null);
        if (cert != null && key == null)
          problems.Add("Supply both --tls-certificate and --tls-key.");
      }
      else
        config = config with { Listen = listen, Address = null, UnixSocket = null };
    }
    else if (settings["port"] != null || settings["unix"] != null)
      config = config with { Listen = null, Address = "127.0.0.1", Port = settings.Number("port", config.Port), UnixSocket = settings["unix"] ?? config.UnixSocket };
    if (cert != null)
      config = config with { Certificate = cert, PrivateKey = key, TlsPfx = null };
    if (pfx != null)
      config = config with { TlsPfx = pfx, Certificate = null, PrivateKey = null };
    config = config with
    {
      Storage = StorageSettings(config.Storage, settings),
      TlsClientCertificates = settings["tls-client-certificates"] ?? config.TlsClientCertificates,
      TlsClientCa = settings["tls-client-ca"] ?? config.TlsClientCa,
      UnixPeerLogins = settings.Switch("unix-peer-logins", config.UnixPeerLogins),
      AllowUnencryptedTcp = settings.Switch("allow-unencrypted-tcp", config.AllowUnencryptedTcp),
      AllowAnonymousAccess = settings.Switch("allow-anonymous-access", config.AllowAnonymousAccess),
      AllowAnonymousContainerCreation = settings.Switch("allow-anonymous-container-creation", config.AllowAnonymousContainerCreation),
      DrainTimeoutSeconds = settings.Number("drain-timeout", config.DrainTimeoutSeconds),
      MetricsListen = settings["metrics-listen"] ?? config.MetricsListen,
      MetricsTokenFile = settings["metrics-token-file"] ?? config.MetricsTokenFile,
      MetricsContainers = settings.Switch("metrics-containers", config.MetricsContainers),
      Backup = Backup(config.Backup, settings),
      MaxConnections = settings.Number("max-connections", config.MaxConnections),
      MaxConcurrentHandlers = settings.Number("max-concurrent-handlers", config.MaxConcurrentHandlers),
      MaxUploadsPerConnection = settings.Number("max-uploads-per-connection", config.MaxUploadsPerConnection)
    };
    // The sockets that systemd passes replace the listeners of the configuration.
    if (command is "init" or "restore" || command == "run" && !Systemd.HasSockets(env, out _))
      config.CheckEndPoints(root.Root, problems);
    else
    {
      config.CheckTransport(problems);
      problems.Check(() => config.MetricsEndPoint(root.Root));
    }
    problems.Check(() => ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxConnections, nameof(config.MaxConnections)));
    problems.Check(() => ZoneTreeBlobServer.ValidateHandlerCount(config.MaxConcurrentHandlers));
    problems.Check(() => ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxUploadsPerConnection, nameof(config.MaxUploadsPerConnection)));
    foreach (var (index, pull) in (config.Pull ?? []).Index())
      problems.Check(() => (pull ?? throw new ArgumentException("The entry is empty.")).Validate(scheduled: true), $"Pull {index + 1}: ");
    if (command == "run")
      config.CheckFiles(root.Root, problems);
    problems.ThrowIfAny();
    return config;
  }

  static BackupConfig Backup(BackupConfig current, SettingReader settings)
  {
    var backup = (current ?? new()).WithLocation(settings["backup-directory"], settings.Under("backup-")).WithSchedule(settings.Under("backup-"));
    settings.Problems.Check(backup.Validate, "Backup: ");
    // The configuration file has no section for backups that all have their defaults.
    return backup == new BackupConfig() ? null : backup;
  }

  static X509Certificate2 Certificate(DataRoot root, DaemonConfig config, Func<string, string> env)
  {
    if (config.TlsPfx != null)
      return X509CertificateLoader.LoadPkcs12FromFile(Path.GetFullPath(config.TlsPfx, root.Root), env("ZTBLOBD_TLS_PASSWORD"));
    return config.Tls is { } tls ?
        PemCertificate.Load(Path.GetFullPath(tls.Certificate, root.Root), Path.GetFullPath(tls.Key, root.Root)) : null;
  }

  sealed class ClientAuthorities : IDisposable
  {
    internal X509Certificate2Collection Roots { get; } = new();

    internal ClientAuthorities(DataRoot root, DaemonConfig config)
    {
      if (config.TlsClientCa == null)
        return;
      Roots.ImportFromPemFile(Path.GetFullPath(config.TlsClientCa, root.Root));
      if (Roots.Count == 0)
        throw new ArgumentException("The client CA file contains no certificates.");
    }

    public void Dispose()
    {
      foreach (var root in Roots)
        root.Dispose();
    }
  }

  /// <summary>The servers that the daemon backs up, with the certificates of their logins.</summary>
  sealed class PullAccess : IDisposable
  {
    readonly List<BackupAccess> opened = [];

    internal PullAccess(List<PullConfig> configs, string root)
    {
      try
      {
        foreach (var config in configs)
          opened.Add(config.Open(root, () => null));
      }
      catch
      {
        Dispose();
        throw;
      }
    }

    internal IReadOnlyList<BlobBackupPull> Pulls => [.. opened.Select(static access => new BlobBackupPull(access.Server, access.Options))];

    public void Dispose()
    {
      foreach (var access in opened)
        access.Dispose();
    }
  }

  /// <summary>Creates a new server for the installer, which has the settings and the password of the administrator.</summary>
  internal static async Task InitializeAsync(DataRoot root, DaemonConfig config, string admin, string password)
  {
    using var ownership = root.Lock();
    root.RequireNew();
    config.EndPoints(root.Root);
    using var check = Certificate(root, config, Environment.GetEnvironmentVariable);
    using var roots = new ClientAuthorities(root, config);
    await root.InitializeAsync(config, ZoneTreeBlobUser.Create(admin, password, isAdmin: true)).ConfigureAwait(false);
  }

  static async Task ServeAsync(DataRoot root, DaemonConfig config, Func<string, string> env, CliTerminal ui, Action ready, CancellationToken token)
  {
    using var certificate = Certificate(root, config, env);
    using var roots = new ClientAuthorities(root, config);
    using var backup = (config.Backup ?? new()).Open(root.Root, () => env("ZTBLOBD_BACKUP_PASSWORD"));
    using var pulls = new PullAccess(config.Pull ?? [], root.Root);
    if (ui.Interactive)
      Log.Terminal = ui;
    var sockets = Systemd.ListenSockets(env);
    try
    {
      var endpoints = sockets.Count == 0 ? config.EndPoints(root.Root) : [];
      foreach (var unix in endpoints.OfType<UnixDomainSocketEndPoint>())
        await ClaimSocketFileAsync(unix.ToString());
      await using var metrics = await ListenForMetricsAsync(root, config, certificate);
      await using var server = await ZoneTreeBlobServer.StartAsync(new()
      {
        DataDirectory = root.Data,
        EndPoints = endpoints,
        ListenSockets = sockets,
        TlsCertificate = certificate,
        TlsClientCertificateMode = config.ClientMode,
        TlsClientCertificateRoots = roots.Roots,
        UnixPeerLogins = config.UnixPeerLogins,
        AllowUnencryptedTcp = config.AllowUnencryptedTcp,
        AllowAnonymousAccess = config.AllowAnonymousAccess,
        AllowAnonymousContainerCreation = config.AllowAnonymousContainerCreation,
        DrainTimeout = TimeSpan.FromSeconds(config.DrainTimeoutSeconds),
        MaxConnections = config.MaxConnections,
        MaxConcurrentHandlers = config.MaxConcurrentHandlers,
        MaxUploadsPerConnection = config.MaxUploadsPerConnection,
        ContainerMetrics = config.MetricsContainers,
        Backup = backup.Options,
        Pulls = pulls.Pulls,
        Storage = config.Storage,
        // Completed backups are at this level, and little else.
        Logger = new ConsoleLogger(ZoneTreeLogLevel.Info)
      }, token);
      metrics?.Serve(output =>
      {
        server.WriteMetrics(output);
        ProcessMetrics.Write(output);
      });
      if (ui.Interactive)
      {
        ui.Title("Serving blobs");
        ui.Row("Data", root.Root);
        foreach (var endpoint in server.LocalEndPoints)
          ui.Row("Listening", $"{DaemonConfig.Describe(endpoint)} ({config.AccessMode(endpoint)})");
        if (metrics != null)
          ui.Row("Metrics", metrics.Address);
        if (config.Backup != null)
          ui.Row("Backups", $"{backup.Options.Location?.ToString() ?? "in the data directory"}, " +
              (config.Backup.Interval is { } interval ? $"every {interval}" : "on request"));
        foreach (var pull in config.Pull ?? [])
          ui.Row("Pulls", $"{pull.Server} to {pull.Directory}, every {pull.Interval}");
        ui.Note("Press Ctrl+C to stop.");
      }
      else
      {
        if (metrics != null)
          Console.WriteLine($"ztblobd metrics on {metrics.Address}");
        foreach (var endpoint in server.LocalEndPoints)
          Console.WriteLine($"ztblobd access on {DaemonConfig.Describe(endpoint)}: {config.AccessMode(endpoint)}");
        Console.WriteLine($"ztblobd listening on {string.Join(", ", server.LocalEndPoints)}");
      }
      var addresses = string.Join(", ", server.LocalEndPoints.Select(DaemonConfig.Describe));
      Systemd.Notify($"READY=1\nSTATUS=Serving {addresses.Replace('\n', ' ').Replace('\r', ' ')}");
      ready?.Invoke();
      try { await server.Drained.WaitAsync(token); }
      catch (OperationCanceledException) when (token.IsCancellationRequested) { }
      finally
      {
        Systemd.Notify("STOPPING=1\nSTATUS=Draining");
        var interrupted = await server.DrainAsync();
        Log.Info($"Drained server. Interrupted {interrupted} busy connection(s). Closing storage.");
      }
    }
    finally
    {
      Log.Terminal = null;
      foreach (var socket in sockets)
        socket.Dispose();
    }
  }

  static async Task<MetricsEndpoint> ListenForMetricsAsync(DataRoot root, DaemonConfig config, X509Certificate2 certificate)
  {
    if (config.MetricsEndPoint(root.Root) is not { } endpoint)
      return null;
    if (endpoint is UnixDomainSocketEndPoint unix)
      await ClaimSocketFileAsync(unix.ToString());
    // A collector on the same host needs no certificate to trust.
    return new(endpoint, DaemonConfig.IsNetwork(endpoint) ? certificate : null, config.ReadMetricsToken(root.Root));
  }

  /// <summary>
  /// Readies a Unix socket's path: its directory exists, and a socket file left by a server that is gone is
  /// removed. A server that still answers there, or a file with content, is an error.
  /// </summary>
  static async Task ClaimSocketFileAsync(string path)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path));
    if (!File.Exists(path))
      return;
    // Windows keeps a socket as an empty file with a reparse point.
    using var pinned = OperatingSystem.IsLinux() ? DataDirectory.Open(path, metadataOnly: true) : null;
    if (OperatingSystem.IsLinux() ? (DataDirectory.Status(pinned).Mode & 0xf000) != 0xc000 : !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
      throw new IOException($"Refusing to replace a non-socket at {path}.");
    using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
    {
      try
      {
        await probe.ConnectAsync(new UnixDomainSocketEndPoint(path)).ConfigureAwait(false);
        throw new IOException($"Another server listens on {path}.");
      }
      catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused && new FileInfo(path).Length == 0)
      {
        // Nothing listens: a socket file a server left behind (a socket has no length; a file with content is
        // not one, and stays).
      }
      catch (SocketException e)
      {
        throw new IOException($"Cannot listen on {path}: {e.Message}", e);
      }
    }
    if (OperatingSystem.IsLinux())
    {
      using var current = DataDirectory.Open(path, metadataOnly: true);
      if (DataDirectory.Status(pinned).Inode != DataDirectory.Status(current).Inode)
        throw new IOException($"Socket changed at {path}.");
    }
    File.Delete(path);
  }
}
