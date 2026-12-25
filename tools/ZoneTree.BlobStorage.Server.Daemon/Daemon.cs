using System.Net;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  const string Help = """
      ztblobd | ZoneTree Blob Storage for Linux

      init     --data PATH [--admin NAME] [--port PORT] [--unix PATH]
      run      --data PATH
      user     --data PATH --user NAME [--create-containers]
      backup   --data PATH --name NAME [--admin NAME]
      restore  --from BACKUP --data NEW_PATH [--admin NAME] [--port PORT]
      install  --data PATH [--name NAME]
      start | stop | status | uninstall [--name NAME]

      Passwords are read from the terminal or one line on stdin.
      Stop the daemon before adding users or resetting their passwords.
      Backup connects to the running server. Restore initializes a new server.
      Service commands use the current user's systemd manager.
      """;

  public static async Task<int> RunAsync(string[] args, CancellationToken token)
  {
    if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
    {
      Console.WriteLine(Help);
      return 0;
    }
    try
    {
      var command = args[0];
      string[] allowed = command switch
      {
        "init" => ["data", "admin", "port", "unix"],
        "run" => ["data"],
        "user" => ["data", "user", "create-containers"],
        "backup" => ["data", "admin", "name"],
        "restore" => ["data", "admin", "port", "from"],
        "install" => ["data", "name"],
        "start" or "stop" or "status" or "uninstall" => ["name"],
        _ => throw new ArgumentException($"Unknown command '{command}'. Run ztblobd --help.")
      };
      if (!TryParseFlags(args[1..], allowed.Select(n => (n, n == "create-containers", false)), out var flags, out var error, false))
        throw new ArgumentException(error);
      if (flags.ContainsKey("help"))
      {
        Console.WriteLine(Help);
        return 0;
      }
      string Get(string flag, string fallback = null) => flags.TryGetValue(flag, out var values) ? values.Single() : fallback;
      string Required(string flag) => !string.IsNullOrWhiteSpace(Get(flag)) ? Get(flag) : throw new ArgumentException($"Missing --{flag}.");

      if (command is "start" or "stop" or "status" or "install" or "uninstall")
        return await Service.RunAsync(command, Get("name", "default"), command == "install" ? Required("data") : null);

      var root = new DataRoot(Required("data"));
      var admin = Get("admin", "admin");
      if (command == "backup")
      {
        var config = root.ReadConfig();
        var name = Required("name");
        await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
        {
          Host = config.Address switch { "0.0.0.0" => "127.0.0.1", "::" => "::1", _ => config.Address },
          Port = config.Port,
          UnixSocket = config.UnixSocket == null ? null : Path.GetFullPath(config.UnixSocket, root.Root),
          UseTls = config.Certificate != null && config.UnixSocket == null,
          UserName = admin,
          Password = Console.IsInputRedirected ? Console.ReadLine() : Prompt("Password: ")
        }, token);
        await client.BackupAsync(name, token);
        Console.WriteLine(Path.Combine(root.Data, "backups", name));
        return 0;
      }

      using var ownership = root.Lock();
      if (command is "init" or "restore")
      {
        root.RequireNew();
        var config = new DaemonConfig { Port = int.Parse(Get("port", "7800")), UnixSocket = Get("unix") };
        config.EndPoints(root.Root);
        var administrator = Login.From(ZoneTreeBlobUser.Create(admin, ReadPassword(admin), isAdmin: true));
        if (command == "restore")
          await ZoneTreeBlobServer.RestoreAsync(Required("from"), root.Data, token);
        root.Initialize(config, administrator);
        Console.WriteLine($"Initialized {root.Root} for {admin}.");
        return 0;
      }
      if (command == "user")
      {
        var name = Required("user");
        var users = root.ReadUsers();
        var previous = users.FirstOrDefault(u => u.Name == name);
        var login = ZoneTreeBlobUser.Create(name, ReadPassword(name), previous?.Admin == true,
            bool.Parse(Get("create-containers", (previous?.CanCreate ?? false).ToString())));
        root.SaveUsers([.. users.Where(u => u.Name != name), Login.From(login)]);
        Console.WriteLine($"Updated {name}.");
        return 0;
      }

      await ServeAsync(root, token);
      return 0;
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { return 0; }
    catch (Exception error)
    {
      Console.Error.WriteLine($"ztblobd {args[0]} failed. {error.Message}");
      return 1;
    }
  }

  static async Task ServeAsync(DataRoot root, CancellationToken token)
  {
    var config = root.ReadConfig();
    using var certificate = config.Certificate == null ? null : X509Certificate2.CreateFromPemFile(
        Path.GetFullPath(config.Certificate, root.Root), Path.GetFullPath(config.PrivateKey ?? config.Certificate, root.Root));
    await using var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = root.Data,
      EndPoints = config.EndPoints(root.Root),
      Users = root.ReadUsers().Select(login => login.User()).ToArray(),
      TlsCertificate = certificate,
      MaxConnections = config.MaxConnections,
      MaxUploadsPerConnection = config.MaxUploadsPerConnection,
      Storage = config.Storage
    }, token);
    Console.WriteLine($"ztblobd listening on {string.Join(", ", server.LocalEndPoints)}");
    Systemd.Notify("READY=1");
    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
    finally { Systemd.Notify("STOPPING=1"); }
  }
}
