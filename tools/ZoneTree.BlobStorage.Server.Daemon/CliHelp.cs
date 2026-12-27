using System.Runtime.InteropServices;

namespace ZoneTree.BlobStorage.Server.Daemon;

sealed partial class CliTerminal
{
  int Width => !Console.IsOutputRedirected && Console.WindowWidth > 0 ? Math.Min(Console.WindowWidth, 100) : 88;

  void Example(string command) => output.WriteLine($"     {Accent(command)}");

  void Text(string text, int indent = 5)
  {
    var width = Math.Max(24, Width - indent - 1);
    var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    var line = "";
    foreach (var word in words)
    {
      if (line.Length > 0 && line.Length + 1 + word.Length > width)
      {
        output.WriteLine(line);
        line = "";
        output.Write(new string(' ', indent));
      }
      line = line.Length == 0 ? word : line + " " + word;
    }
    output.WriteLine(line);
  }

  void Detail(string text)
  {
    output.Write("     ");
    Text(text);
  }

  void Item(string name, string description, int column = 22)
  {
    // On narrow terminals keep the flag intact and put its argument with the description.
    var space = name.IndexOf(' ');
    if (name.Length + 5 > Width && space > 0)
    {
      description = name[(space + 1)..] + " " + description;
      name = name[..space];
    }
    output.Write($"     {Accent(name)}");
    var minWidth = description.Contains(' ') ? Math.Min(description.Length, 29) : description.Length;
    if (name.Length + 2 > column || Width < column + 6 + minWidth)
    {
      output.Write("\n       ");
      Text(description, 7);
    }
    else
    {
      output.Write(new string(' ', column - name.Length));
      Text(description, column + 5);
    }
  }

  public void Welcome()
  {
    var exe = Cli.Executable;
    Title();
    if (Cli.IsNative)
    {
      if (OperatingSystem.IsLinux() && File.Exists(new LinuxHost(ServiceInstance.Default).UnitPath))
      {
        Section("Manage the service");
        Example($"{exe} status");
        Example($"{exe} logs --follow");
      }
      else
      {
        Section("Install as a service");
        Example($"{Cli.Elevated} install");
      }
    }
    if (Cli.IsNative)
      Example($"{exe} instances");
    Section("Run locally");
    if (!new DataRoot("./data").IsInitialized)
      Example($"{exe} init --data ./data --admin admin");
    Example($"{exe} run --data ./data");
    Blank();
    Command("All commands", $"{exe} --help");
    Blank();
  }

  public void VersionInfo(string server, string engine)
  {
    if (Console.IsOutputRedirected)
    {
      output.WriteLine($"ztblobd {Cli.Version} (ZoneTree.BlobStorage.Server {server}, ZoneTree {engine})");
      return;
    }
    var build = Cli.IsNative ? "Native AOT" : RuntimeInformation.FrameworkDescription;
    Title($"ztblobd  {Muted("·")}  {RuntimeInformation.RuntimeIdentifier}  {Muted("·")}  {build}");
    Blank();
    Item("ZoneTree.BlobStorage.Server", server);
    Item("ZoneTree", engine);
    Blank();
  }

  public int Help(string topic, ServiceInstance selected = null)
  {
    var exe = Cli.Executable;
    var instance = selected ?? ServiceInstance.Default;
    var windows = OperatingSystem.IsWindows();
    var service = windows ? "Windows service" : "systemd service";
    switch (topic)
    {
      case null or "help" or "--help" or "-h":
        Title($"{exe} {Accent("<command>")} {Muted("[options]")}");
        Section("Local server");
        Item("init", "Create a blob store and its first administrator.");
        Item("run", "Start the server in the foreground.");
        Item("user", "Manage live accounts and recover passwords offline.");
        Item("checkpoint", "Move metadata to disk. Add --wait to wait for completion.");
        Item("compact", "Compact blob volumes and metadata.");
        Item("sync-wal", "Flush completed writes to disk.");
        Item("maintenance", "Inspect and manage ZoneTree merges.");
        Item("drain", "Stop accepting work and shut down after active transfers finish.");
        Item("backup", "Create, list, verify and delete backups, or pull those of another server.");
        Item("restore", "Restore a backup into a new data directory.");
        Item("protect-password", "Store a password encrypted in a file for a schedule or a script.");
        Section("Blobs");
        Item("blob", "List, upload, download, copy, rename, delete and restore blobs.");
        Item("container", "List, create, show, share and delete containers.");
        Section(windows ? "Windows service" : "Linux service");
        Item("instances", "List installed instances, their status, listeners and paths.");
        Item("install", $"Set up a {service} with the wizard or flags.");
        Item("status", "Show the service state, startup and listeners.");
        Item("logs [--follow]", "Read recent log entries or follow them live.");
        Item("start, stop, restart", "Control the service.");
        Item("autostart on|off", "Start the service at boot, or only on start.");
        Item("disable, enable", "Block every start of the service, or allow it again.");
        Item("upgrade", "Install a new release and restart a running server.");
        Item("uninstall", "Remove the service and keep the data.");
        Detail("Use --name <name> on service commands to select an instance. The default name is default.");
        if (!windows)
          Detail("Use --user-service to manage a per-user installation.");
        Section("Help and output");
        Item("-h, --help", "List commands or use <command> --help for details.");
        Item("--version", "Show daemon, server and engine versions.");
        Item("--no-color", "Disable colors. Also honors NO_COLOR.");
        Blank();
        Command("Setup", $"{exe} install --help");
        Command("Configuration", $"{exe} run --help");
        break;

      case "instances":
        Title("Installed instances");
        Example($"{exe} instances");
        Detail("List running and stopped installations. Each has its own process, executable, data and listeners.");
        break;

      case "init":
      case "restore":
        var restore = topic == "restore";
        Title(restore ? "Restore a backup" : "Initialize a data directory");
        Section("Usage");
        Example($"{exe} {topic} --data ./data --admin admin" + (restore ? $" --from {BackupExample}" : ""));
        if (restore)
          Example($"{exe} restore --data ./data --from-server backup.example.com --from-container media-backup --from-user media-backup");
        Detail("Creates ztblobd.json and the shared metadata tree offline. Refuses an existing server.");
        if (restore)
        {
          Detail("Needs only the backups, not the server that made them. Permissions retain principal names. Recreate other logins after restore.");
          Item("--name <name>", "Backup to restore. Defaults to the newest one.", 27);
          BackupSourceHelp();
        }
        Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]", 27);
        Item("--admin <name>", "First administrator [admin]", 27);
        PasswordHelp();
        ListenerHelp();
        break;

      case "user":
        Title("Manage accounts on a running server");
        Example($"{exe} user list --data ./data");
        Example($"{exe} user create alice --data ./data --create-containers");
        Example($"{exe} user permissions alice --data ./data --administrator=false --create-containers=false --back-up=false");
        Item("list", "Show names, server grants and disabled status.");
        Item("create <name>", "Create an enabled account.");
        Item("--certificate-only", "Create a VerifyFull login without a password.");
        Item("password <name>", "Change a password and revoke sessions.");
        Item("permissions <name>", "Replace the server grants. Specify all three flags.");
        Item("disable <name>", "Block login and revoke sessions.");
        Item("enable <name>", "Allow login again.");
        Item("disconnect <name>", "End all sessions without changing the login.");
        Item("delete <name>", "Remove the account and its explicit container grants.");
        Section("Online options");
        Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]", 27);
        Item("--config <file>", "Configuration file [ZTBLOBD_CONFIG]", 27);
        Item("--admin <name>", "Administrator login [admin]", 27);
        OnlineLoginHelp();
        Item("--password-file <file>", "New password for create or password [ZTBLOBD_USER_PASSWORD]", 27);
        Item("--administrator", "Grant administration. Use =false to revoke.", 27);
        Item("--create-containers", "Grant container creation. Use =false to revoke.", 27);
        Item("--back-up", "Allow pulling backups of the whole server, and nothing else. Use =false to revoke.", 27);
        Detail("With redirected input, supply the administrator password first, then the new password if needed.");
        Section("Offline recovery");
        Example($"{exe} user --data ./data --user alice --create-containers");
        Detail("Stop the server first. This form creates or resets a login. --admin-password-file supplies that account's new password.");
        Item("--user <name>", "Account to create or update.", 27);
        break;

      case "drain":
        Title("Drain a running server");
        Example($"{exe} drain --data ./data --timeout 30");
        Detail("Requires administrator access. The daemon exits after draining. Zero interrupts busy connections immediately.");
        Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]", 27);
        Item("--config <file>", "Configuration file [ZTBLOBD_CONFIG]", 27);
        Item("--admin <name>", "Administrator login [admin]", 27);
        Item("--timeout <seconds>", "Override the server grace period.", 27);
        OnlineLoginHelp();
        break;

      case "protect-password":
        Title("Store a password for unattended use");
        Example($"{exe} protect-password {(windows ? "media-password" : "~/.config/media-password")}");
        Detail("Asks for the password and writes it encrypted to a file that only its owner can read. Use the file wherever a password file is expected, such as PasswordFile in ztblobd.json or --password-file.");
        if (windows)
          Detail("Windows encrypts it for your account on this machine. For a service, it encrypts for this machine, and only the service and administrators can read the file.");
        else
          Detail("systemd 256 or later encrypts it for the account that owns the file, with the TPM if there is one. Without it, the key comes from the ID of this machine.");
        Detail($"Either way a copy of the file is useless elsewhere. Programs that run as you can still read the password, as can {(windows ? "administrators" : "root")}.");
        Item("--for <service>", "Make the file for the account of an installed service.", 27);
        Item("--replace", "Replace the file if it exists.", 27);
        if (windows)
        {
          Detail("Plain password files work too: one line, in a file that other users cannot read. To encrypt one, pass it as redirected input:");
          Example($"Get-Content media-password | {exe} protect-password --replace media-password.protected");
          Detail("A service needs a file for its own account. Name the service, and run the command as Administrator:");
          Example($"{exe} protect-password --for media {Cli.Quote(Path.Combine(new ServiceInstance("media").WindowsData, "backup-password"))}");
          break;
        }
        Detail("Plain password files work too: one line, with mode 0600. To encrypt one, pass it as redirected input:");
        Example($"{exe} protect-password --replace media-password < media-password");
        Detail("A system service needs a file for its own account. Name the service, and the command offers to go on with sudo:");
        Example($"{exe} protect-password --for media /var/lib/ztblobd/media/backup-password");
        Detail("Without --for, sudo makes the file for the account that owns the directory.");
        break;

      case "sync-wal":
        Title("Sync the shared write-ahead log");
        Example($"{exe} sync-wal --data ./data");
        Detail("Wait for completed writes across all containers to reach disk. Any authenticated login can sync.");
        Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]", 27);
        Item("--config <file>", "Configuration file [ZTBLOBD_CONFIG]", 27);
        Item("--admin <name>", "Login [admin]", 27);
        OnlineLoginHelp();
        break;

      case "checkpoint" or "compact" or "maintenance":
        Title("Storage maintenance");
        Detail("Connect as an administrator. These commands apply to all containers.");
        Example($"{exe} maintenance status --data ./data");
        Example($"{exe} checkpoint --wait --data ./data");
        Example($"{exe} compact --data ./data");
        Item("checkpoint [--wait]", "Start a checkpoint. With --wait, wait until frozen segments reach disk.", 30);
        Item("compact", "Compact fragmented volumes, then checkpoint and merge metadata. Choose at most one filter.", 30);
        Item("compact --metadata-only", "Checkpoint metadata and merge bottom segments.", 30);
        Item("compact --volumes-only", "Compact fragmented volumes regardless of the automatic threshold.", 30);
        Detail("Volumes with pending writes are skipped. Retired files remain until the lease grace period ends and readers release them.");
        Item("maintenance status", "Show memory, disk and bottom segment counts and merge activity.", 30);
        Item("maintenance merge", "Start merging frozen memory segments.", 30);
        Item("maintenance merge-bottom", "Start a bottom merge. --from and --to are inclusive indexes, newest first. Defaults to all.", 30);
        Item("maintenance merge-all", "Merge all current bottom segments and wait.", 30);
        Item("maintenance wait", "Wait for background merges to finish.", 30);
        Item("maintenance cancel", "Ask running merges to stop.", 30);
        Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]", 27);
        Item("--config <file>", "Configuration file [ZTBLOBD_CONFIG]", 27);
        Item("--admin <name>", "Administrator login [admin]", 27);
        OnlineLoginHelp();
        break;

      case "blob":
        Title("Work with blobs");
        Example($"{exe} blob list media --data ./data");
        Example($"{exe} blob upload report.pdf media/reports/ --server media.example.com --user alice");
        Example($"{exe} blob upload ./photos media/photos/");
        Example($"{exe} blob download media/photos/ ./photos");
        Example($"{exe} blob download media/reports/notes.txt - | {(windows ? "more" : "less")}");
        Detail("Name a blob as container/name. A name that ends with a slash is a folder, and a container alone is all of it.");
        Item("list <container>[/<prefix>]", "List blobs and folders.", 34);
        Item("  --recursive", "List what is in the folders too.", 34);
        Item("  --versions", "List earlier versions and deleted blobs, with the version that show, download, copy, restore and delete take.", 34);
        Item("upload <file>... <destination>", "Upload files, or everything in directories, into a folder. A single file can get a full name. Use - for standard input.", 34);
        Item("  --content-type <type>", "Content type of the blobs.", 34);
        Item("  --metadata <name=value>", "Metadata entry of the blobs. Can be repeated.", 34);
        Item("  --skip-existing", "Leave out what is there already, by name. For downloads too.", 34);
        Item("download <blob> [<file>]", "Download a blob, by default into this directory. Use - for standard output.", 34);
        Item("download <folder/> <directory>", "Download everything in a folder.", 34);
        Item("show <blob>", "Show the size, times, version, checksum and metadata.", 34);
        Item("copy <blob> <destination>", "Copy a blob on the server, also to another container.", 34);
        Item("rename <blob> <destination>", "Rename a blob within its container.", 34);
        Item("delete <blob>...", "Delete blobs.", 34);
        Item("  --recursive", "Delete every blob in folders. Asks first in a terminal.", 34);
        Item("restore <blob> --version <v>", "Make an earlier version current, also of a deleted blob.", 34);
        Item("--version <version>", "Use this version for show, download, copy, restore or delete.", 34);
        Section("Encrypted containers");
        Item("--key-file <file>", "File with the key [ZTBLOBD_KEY_FILE]. Repeat it for older keys. The first one encrypts.", 34);
        Item("--name-key-file <file>", "File with the key of the names [ZTBLOBD_NAME_KEY_FILE]", 34);
        ConnectionHelp();
        break;

      case "container":
        Title("Work with containers");
        Example($"{exe} container create media --versioning --data ./data");
        Example($"{exe} container grant media alice read,write --data ./data");
        Item("list", "List the containers that you can use.", 34);
        Item("create <name>", "Create a container.", 34);
        Item("  --versioning", "Keep earlier versions of blobs, and deleted ones.", 34);
        Item("show <name>", "Show the settings, the contents and the permissions.", 34);
        Item("grant <name> <user> <permissions>", "Replace the permissions of a user: read, write and administer with commas between them, or all, or none.", 34);
        Item("  --everyone", "Replace those of everyone. Leave the user out.", 34);
        Item("delete <name>", "Delete an empty container.", 34);
        Item("  --recursive", "Delete it with its blobs. Asks first in a terminal.", 34);
        ConnectionHelp();
        break;

      case "backup":
        Title("Back up a running instance");
        Example($"{exe} backup --data ./data");
        Example($"{exe} backup list --data ./data");
        Example($"{exe} backup verify --from {BackupExample}");
        Example($"{exe} backup pull --server media.example.com --user backup --directory {(windows ? @"D:\backups\media" : "~/backups/media")}");
        Detail("Connect with an administrator login. Backups go where the server's configuration says, by default to storage/backups. Each sends only what changed. See run --help for the location and the schedule.");
        Item("backup [--name <name>]", "Back up now. A backup with a name stays until you delete it. Others follow the retention rules.", 30);
        Item("backup --take-over", "Use a location that another storage has used, or start anew where the backups are gone.", 30);
        Item("backup list", "List the backups, newest first.", 30);
        Item("backup verify", "Read a whole backup and check it. Defaults to the newest one.", 30);
        Item("  --remove-damaged", "Delete what is damaged, so the next backup sends it again.", 30);
        Item("backup delete --name <name>", "Delete a backup and reclaim its space.", 30);
        Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]", 27);
        Item("--config <file>", "Configuration file [ZTBLOBD_CONFIG]", 27);
        Item("--name <name>", "Name of the backup.", 27);
        Item("--admin <name>", "Administrator login [admin]", 27);
        OnlineLoginHelp();
        Section("Without the server");
        Detail("List and verify also read a location directly, for example after the loss of its server. In a directory, delete and --remove-damaged work too.");
        BackupSourceHelp();
        Section("Pull from another server");
        Detail($"Backs up another server into a directory here, over a connection from here. Needs no server here, and a login there made with user create --back-up. Each pull copies only what changed. To pull on a schedule, add Pull to ztblobd.json or run this command from {(windows ? "Task Scheduler" : "cron")}.");
        Item("--server <host:port>", "Server to back up. The port defaults to 7800.", 34);
        Item("--directory <dir>", "Directory for the backups of this server alone.", 34);
        BackupLoginHelp("", "ZTBLOBD_PULL_PASSWORD or the hidden prompt");
        Item("--name <name>", "Name the backup, which then stays until you delete it.", 34);
        Item("--keep-last, --keep-daily, --keep-weekly <n>", "Keep the newest backups, or the newest of this many days or weeks. Without one, all stay.", 34);
        Item("--maximum-bytes-per-second <size>", "Average speed limit, from 64KiB.", 34);
        Item("--take-over", "Use the directory of another storage, or an empty one when no terminal is attached.", 34);
        break;

      case "run":
        RunHelp();
        break;

      case "install":
        Title($"Install a {service}");
        Section("Interactive setup");
        Example($"{Cli.Elevated} install");
        Example($"{Cli.Elevated} install --name analytics --listen 127.0.0.1:7801");
        Blank();
        Detail("At the service name prompt, press Enter for default or type a name. Pass --name to skip this prompt.");
        Detail("Omit --listen to select an available loopback port automatically.");
        Detail("Supply any settings you already know. The wizard asks for the rest and shows a plan before applying changes.");
        Section("Service");
        if (windows)
        {
          Item("--bin-dir <dir>", $"Protected executable directory [{instance.WindowsBin}]", 27);
          Item("--data <dir>", $"Local data directory [{instance.WindowsData}]", 27);
          Item("--grant-data-access", "Replace the permissions of an existing data directory to allow only the service, Administrators and SYSTEM.", 27);
          Item("--service-user <user>", $"Existing Windows account [{instance.WindowsAccount}]. A local or domain user needs Log on as a service.", 27);
          Item("--service-password-file <file>", "Windows account password for a new registration. Also accepts ZTBLOBD_SERVICE_PASSWORD or a hidden prompt.", 27);
        }
        else
        {
          Item("--bin-dir <dir>", $"Executable directory [{instance.LinuxBin}]. Use a root-owned path without group or public write access.", 27);
          Item("--data <dir>", $"Absolute path [{instance.LinuxData}]. The wizard asks before changing directory access.", 27);
          Item("--service-user <user>", $"Linux service account [{ServiceUnit.LinuxUser}]. Instances may share a non-root account and its file permissions.", 27);
          Item("--grant-data-access", "Allow changing this directory's group to the service account's primary group and granting it rwx when needed. Keeps the owner, parents and contents unchanged.", 27);
          Item("--take-system-ownership", "Transfer the private configuration and lock files. Storage permissions are checked separately.", 27);
        }
        Item("--no-start", "Skip starting the service now.", 27);
        Item("--no-autostart", "Start only on demand, not at boot.", 27);
        Section("New data directory");
        Item("--admin <name>", "First blob store administrator [admin]", 27);
        Item("--admin-password-file <file>", "Password file, plain or from protect-password. Takes precedence over ZTBLOBD_ADMIN_PASSWORD.", 27);
        ListenerHelp(install: true);
        Detail(windows ? "Only the service, Administrators and SYSTEM can open a new data directory. The account needs readable TLS files."
            : "A new data directory uses mode 0750. The account needs access through parent directories, read and write access to the data, and readable TLS files.");
        Detail("To reuse existing data, omit administrator and listener options." + (windows ? "" : " For socket activation, use the manual systemd units."));
        Section("Unattended setup");
        if (windows)
          Example($@"{exe} install --non-interactive --admin-password-file C:\secrets\ztblobd");
        else
        {
          Example($"{Cli.Elevated} install --non-interactive \\");
          Example("  --admin-password-file /run/secrets/ztblobd");
        }
        break;

      case "upgrade":
        Title($"Upgrade the {service}");
        Section("From the new release");
        Example($"{Cli.Elevated} upgrade");
        Blank();
        Detail("Drain a running server, replace its executable and wait for it to report ready. A stopped service stays stopped.");
        Detail("Back up the data first. If startup fails, rollback restores the previous executable only.");
        break;

      case "uninstall":
        Title($"Remove the {service}");
        Section("Keep your data");
        Example($"{Cli.Elevated} uninstall");
        Blank();
        Detail("Stop the service and remove the registration and executable. Keep the service account, containers, configuration and backups.");
        Section("Erase the data directory");
        Example($"{Cli.Elevated} uninstall --purge");
        Blank();
        Note("Permanently deletes all data, including backups.");
        Detail("Type the exact directory path to confirm. " + (windows ? "Purge refuses links, junctions and mounted directories."
            : "Purge refuses mounts and data the service account cannot delete."));
        break;

      case "start" or "stop" or "restart" or "status" or "logs":
        Title(ServicePlatform);
        Section("Usage");
        Example($"{(topic == "status" || topic == "logs" ? exe : Cli.Elevated)} {topic}");
        Blank();
        Detail(topic switch
        {
          "start" => "Start the server and wait for it to report ready.",
          "stop" => "Drain active sessions, close storage and stop the server.",
          "restart" => "Stop the server gracefully, then start with the current configuration.",
          "status" => "Show the service state, startup setting and process details. Returns zero when running.",
          _ => windows ? "Show the last 50 entries of the service in the Windows Application log." : "Show the last 50 journal entries for the selected systemd unit."
        });
        if (topic == "logs")
        {
          Section("Follow live");
          Example($"{exe} logs --follow");
          Detail("Press Ctrl+C to stop following.");
        }
        break;

      case "autostart":
        Title(ServicePlatform);
        Section("Usage");
        Example($"{Cli.Elevated} autostart on");
        Example($"{Cli.Elevated} autostart off");
        Blank();
        Detail("Start the server at boot, or only on start. A running server keeps running. For a disabled service, the setting applies once it is enabled.");
        break;

      case "disable" or "enable":
        Title(ServicePlatform);
        Section("Usage");
        Example($"{Cli.Elevated} {topic}");
        Blank();
        Detail(topic == "disable"
            ? "Block every start until enable: at boot, by start or restart, and after a crash. A running server drains and stops as with stop. Data and settings stay."
            : "Allow the service to start again, with the autostart setting it had. Enable starts nothing; run start next.");
        break;

      case "version" or "--version":
        Title("Version information");
        Blank();
        Example($"{exe} --version");
        Detail("Show the daemon, server and engine versions.");
        break;

      default:
        return Failure(null, $"Unknown command '{topic}'.", 2);
    }
    if (topic is "install" or "upgrade" or "uninstall" or "status" or "logs" or "start" or "stop" or "restart"
        or "autostart" or "disable" or "enable")
    {
      Section("Instance");
      Item("--name <name>", "Select a service [default]. Names are case-insensitive. Use letters A-Z, digits, dots, underscores or hyphens. Start with a letter or digit.");
      Example($"{(topic == "status" || topic == "logs" ? exe : Cli.Elevated)} {topic}{(topic == "autostart" ? " on" : "")} --name analytics");
    }
    if (!windows && (topic is "install" or "uninstall" or "start" or "stop" or "status" or "restart"))
      Item("--user-service", "Use the per-user systemd manager. Install requires --data and uses the current binary in place.");
    if (topic is "install" or "upgrade" or "uninstall")
    {
      Section("Options");
      Item("--dry-run", "Preview without changes or passwords.");
      Item("--non-interactive", "Use supplied options and defaults without prompts. Required to apply changes with redirected input or output.");
      Item("--no-color", "Disable colors.");
    }
    Blank();
    return 0;
  }

  static string BackupExample => OperatingSystem.IsWindows() ? @"D:\backups\ztblobd" : "/mnt/backup/ztblobd";

  void ConnectionHelp()
  {
    Section("Connection");
    Detail("Without options, the server is the one on port 7800 of this machine. Each option can also be a variable, such as ZTBLOBD_SERVER or ZTBLOBD_PASSWORD_FILE.");
    Item("--server <host:port>", "Server to use. The port defaults to 7800. Or unix:/path for a socket.", 34);
    Item("--data <dir>", "Data root of a server on this machine [ZTBLOBD_DATA_ROOT]", 34);
    Item("--config <file>", "Its configuration file [ZTBLOBD_CONFIG]", 34);
    Item("--user <name>", "Login [admin]." + (OperatingSystem.IsWindows() ? "" : " On a socket with peer login, your Linux user name."), 34);
    Item("--password-file <file>", "File with the password, or use ZTBLOBD_PASSWORD, redirected stdin or the hidden prompt.", 34);
    Item("--anonymous", "Connect without a login, with the permissions of everyone.", 34);
    Item("--tls-root-certificate <pem>", "Trust this CA for the server.", 34);
    Item("--tls-client-certificate <pem>", "Present a client certificate.", 34);
    Item("--tls-client-key <pem>", "Client key if separate from the certificate.", 34);
    Item("--allow-unencrypted-tcp", "Connect without TLS, for example inside a VPN.", 34);
  }

  void OnlineLoginHelp()
  {
    PasswordHelp();
    Item("--tcp", "Use TCP even when a Unix socket is configured.", 34);
    Item("--tls-client-certificate <pem>", "Present a client certificate over TCP.", 34);
    Item("--tls-client-key <pem>", "Client key if separate from the certificate.", 34);
    Item("--tls-root-certificate <pem>", "Trust this CA for the server over TCP.", 34);
    Item("--certificate-login", "Omit SCRAM for a certificate-only login.", 34);
    if (!OperatingSystem.IsWindows())
      Detail("On a peer-authenticated socket the login defaults to your Linux user name and needs no password.");
  }

  void BackupSourceHelp()
  {
    Item("--from <dir>", "Directory with the backups.", 34);
    Item("--from-server <host:port>", "Server with the backups. The port defaults to 7800.", 34);
    Item("--from-container <name>", "Container with the backups.", 34);
    BackupLoginHelp("from-", "ZTBLOBD_FROM_PASSWORD or the hidden prompt");
  }

  void BackupLoginHelp(string prefix, string password)
  {
    Item($"--{prefix}user <name>", "Login on that server.", 34);
    Item($"--{prefix}password-file <file>", $"File with the password, or use {password}.", 34);
    Item($"--{prefix}tls-root-certificate <pem>", "Trust this CA for that server.", 34);
    Item($"--{prefix}tls-client-certificate <pem>", "Present a client certificate.", 34);
    Item($"--{prefix}tls-client-key <pem>", "Client key if separate from the certificate.", 34);
    Item($"--{prefix}allow-unencrypted-tcp", "Connect without TLS, for example inside a VPN.", 34);
  }

  void PasswordHelp() =>
      Item("--admin-password-file <file>", "File with the password, or use ZTBLOBD_ADMIN_PASSWORD, redirected stdin or the hidden prompt.", 27);

  void ListenerHelp(bool install = false)
  {
    if (!install)
    {
      Item("--port <port>", "Loopback port [7800]. Use zero for an available port.", 27);
      Item("--unix <path>", "Additional socket path relative to the data root.", 27);
      Item("--max-connections <n>", "Connections per listener [1024]", 27);
      Item("--max-concurrent-handlers <n>", "General handlers per connection, 1 to 1024 [256]", 27);
      Item("--max-uploads-per-connection <n>", "Concurrent uploads per connection [128]", 27);
    }
    Item("--allow-unencrypted-tcp", "Allow TCP without TLS outside loopback.", 38);
    Item("--allow-anonymous-access", "Accept anonymous clients with Everyone grants.", 38);
    Item("--allow-anonymous-container-creation", "Let anonymous clients create containers. Requires --allow-anonymous-access.", 38);
    if (!OperatingSystem.IsWindows())
      Item("--unix-peer-logins", "Require matching Linux user names on Unix sockets. Password optional.", 32);
    Item("--tls-client-certificates <mode>", "none (default), verify-ca or verify-full", 34);
    Item("--tls-client-ca <pem>", "Trusted client CA bundle for either verification mode.", 32);
    Item("--drain-timeout <seconds>", $"Grace period for drain, {(OperatingSystem.IsWindows() ? "stop" : "SIGTERM")} and Ctrl+C [30]", 32);
    Item("--listen <endpoint>", install
        ? "Repeat for multiple addresses. Omit for a free loopback port starting at 7800. Supply only unix: and an absolute path for a socket without TCP."
        : "Repeat for multiple addresses. Use instead of --port and --unix. Run overrides replace the saved listeners.", 27);
    Detail("Examples include 127.0.0.1:7800, [::1]:7800, *:7800 and " + (OperatingSystem.IsWindows() ? @"unix:C:\data\ztblobd.sock." : "unix:/run/ztblobd.sock."));
    Item("--tls-certificate <pem>", "Server certificate for TCP. Required outside loopback by default.", 27);
    Item("--tls-key <pem>", "Private key for the server certificate.", 27);
    if (!install)
    {
      Item("--tls-pfx <file>", "PKCS#12 certificate. Use ZTBLOBD_TLS_PASSWORD for the password.", 27);
      Section("Metrics");
      Item("--metrics-listen <endpoint>", "Serve Prometheus metrics at /metrics on this address, such as 127.0.0.1:9780. Off by default.", 32);
      Item("--metrics-token-file <file>", "Bearer token that requests need, on one line. Required with TLS outside loopback.", 32);
      Item("--metrics-containers", "Report each container too, under its name.", 32);
      Section("Backups");
      Item("--backup-directory <dir>", "Back up to this directory, on another disk than the data. Use this or a server.", 34);
      Item("--backup-server <host:port>", "Back up to another ztblobd. The port defaults to 7800.", 34);
      Item("--backup-container <name>", "Container with the backups.", 34);
      BackupLoginHelp("backup-", "ZTBLOBD_BACKUP_PASSWORD");
      Item("--backup-interval <hh:mm:ss>", "Back up this often. Without it, only on request.", 34);
      Item("--backup-keep-last <n>", "Keep this many of the newest backups. Without a keep option, all stay.", 34);
      Item("--backup-keep-daily <n>", "Keep the newest backup of this many days.", 34);
      Item("--backup-keep-weekly <n>", "Keep the newest backup of this many weeks.", 34);
      Item("--backup-maximum-bytes-per-second <size>", "Average speed limit, from 64KiB.", 34);
      Section("Storage");
      Item("--storage-volume-size", "Volume target [1GiB, minimum 8MiB]", 33);
      Item("--storage-synchronous", "WAL sync policy [normal] or full for every blob write", 33);
      Item("--storage-inline-size", "Largest inline object [4KiB, maximum 64KiB]", 33);
      Item("--storage-compaction-threshold", "Unused fraction for automatic compaction [0.5]", 33);
      Item("--storage-compaction-interval", "Compaction interval [00:01:00]", 33);
      Item("--storage-download-lease", "Reader lease [00:01:00]", 33);
      Item("--storage-stage-lifetime", "Staged blob lifetime [1.00:00:00]", 33);
      Item("--storage-stage-sweep-interval", "Expired stage scan interval [01:00:00]", 33);
      Section("ZoneTree metadata");
      Item("--storage-mutable-segment-max-item-count", "Memory segment capacity [1000000]", 46);
      Item("--storage-disk-segment-max-item-count", "Disk segment capacity [20000000]", 46);
      Detail("Settings apply at open. Sizes accept bytes, KiB, MiB or GiB. Use hh:mm:ss for intervals.");
      foreach (var option in Cli.EngineSettings(new()))
      {
        var type = option.Property.PropertyType;
        var kind = type == typeof(bool) ? "true|false" : type == typeof(TimeSpan) ? "hh:mm:ss" :
            type == typeof(ZoneTree.Options.CompressionMethod) ? "Zstd|None" :
            type == typeof(ZoneTree.Options.DiskSegmentMode) ? "MultiPartDiskSegment|SingleDiskSegment" :
            ConfigJson.IsSize(option.Property.Name) ? "size" : "number";
        Item("--storage-" + option.Flag, $"{kind} [{option.Property.Get(option.Group)}]", 60);
      }
    }
  }

  void RunHelp()
  {
    Title("Run a foreground server");
    Section("Usage");
    Example($"{Cli.Executable} run --data ./data");
    Example($"{Cli.Executable} --config {(OperatingSystem.IsWindows() ? @".\data\ztblobd.json" : "/etc/ztblobd.json")}");
    Detail("Flags override environment variables, which override the file. With a configuration, run is optional.");
    Section("Settings");
    Item("--config <file>", "Configuration file [ZTBLOBD_CONFIG]", 32);
    Item("--data <dir>", "Data root [ZTBLOBD_DATA_ROOT]. Defaults to the configuration directory.", 32);
    ListenerHelp();
    Detail("Set ZTBLOBD_LISTEN to a comma-separated list. Other variables use ZTBLOBD_ followed by the uppercase option with underscores.");
    Detail(OperatingSystem.IsWindows() ? "Ctrl+C stops the foreground server." : "SIGTERM or Ctrl+C stops the foreground server. The manual systemd socket unit can supply the listeners.");
  }
}
