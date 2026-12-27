using System.Globalization;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  /// <summary>The flags that name a location of backups directly, for when its server is gone or on another machine.</summary>
  static IEnumerable<(string Flag, bool IsSwitch, bool IsList)> SourceFlags() =>
      [("from", false, false), .. BackupConfig.LocationFlags.Select(static flag => ("from-" + flag.Flag, flag.IsSwitch, false))];

  static bool NamesSource(Dictionary<string, List<string>> flags) => SourceFlags().Any(flag => flags.ContainsKey(flag.Flag));

  /// <summary>Opens the location that <c>--from</c> or <c>--from-server</c> names.</summary>
  static BackupAccess OpenSource(Dictionary<string, List<string>> flags, Func<string, string> env)
  {
    string Get(string flag) => flags.GetValueOrDefault(flag)?.Single();
    var problems = new ConfigProblems();
    var source = new BackupConfig().WithLocation(Get("from"), new SettingReader(Get, problems, "from-"));
    problems.ThrowIfAny();
    if (!source.HasLocation)
      throw new ArgumentException("Supply --from with a backup directory, or --from-server with --from-container and --from-user.");
    return source.Open(Environment.CurrentDirectory, () => env("ZTBLOBD_FROM_PASSWORD") ??
        (source.TlsClientCertificate != null || Console.IsInputRedirected ? null : Prompt($"Password of {source.User} on {source.Server}: ")));
  }

  /// <summary>The flags that back up another server into a directory here, which needs no server here.</summary>
  static IEnumerable<(string Flag, bool IsSwitch, bool IsList)> PullFlags() =>
      [("directory", false, false), .. BackupSettings.LoginFlags.Select(static flag => (flag.Flag, flag.IsSwitch, false)),
      .. BackupSettings.LimitFlags.Select(static flag => (flag, false, false)), ("name", false, false), ("take-over", true, false), ("no-color", true, false)];

  static async Task PullBackupAsync(Func<string, string> option, Func<string, string> env, CliTerminal ui, CancellationToken token)
  {
    var problems = new ConfigProblems();
    var config = new PullConfig().WithFlags(new SettingReader(option, problems));
    foreach (var (flag, value) in new[] { ("server", config.Server), ("user", config.User), ("directory", config.Directory) })
      if (string.IsNullOrWhiteSpace(value))
        problems.Add($"Missing --{flag}.");
    problems.ThrowIfAny();
    config.Validate(scheduled: false);
    using var access = config.Open(Environment.CurrentDirectory, () => env("ZTBLOBD_PULL_PASSWORD") ??
        (config.TlsClientCertificate != null || Console.IsInputRedirected ? null : Prompt($"Password of {config.User} on {config.Server}: ")));
    var location = access.Options.Location;
    // Nobody would notice that the disk with the backups is not mounted, and that a full one goes to the disk below it.
    var refusal = ui.Interactive ? null
        : $"There are no backups at {location} yet. Check that it is mounted. Run the first pull in a terminal, or add --take-over to start here.";
    var work = new WorkCounts();
    var pull = location.PullAsync(access.Server, option("name"), config.Options(null), bool.Parse(option("take-over") ?? "false"), refusal, work, token);
    if (ui.Interactive)
    {
      while (await Task.WhenAny(pull, Task.Delay(TimeSpan.FromSeconds(1), token)) != pull)
        ui.Progress($"Received {FormatSize(Interlocked.Read(ref work.BackupBytes))}");
      ui.Progress(null);
    }
    var backup = await pull;
    ui.Done($"Created backup {backup.Name} of {config.Server}. Received {FormatSize(backup.SentBytes)} of {FormatSize(backup.Size)}.");
  }

  static void ValidateBackupAction(string action, Dictionary<string, List<string>> flags)
  {
    if (action is not (null or "list" or "verify" or "delete"))
      throw new ArgumentException("Expected backup, backup list, backup verify, backup delete or backup pull.");
    if (action == null && NamesSource(flags))
      throw new ArgumentException("A new backup goes to the location in the server's configuration.");
    if (action == "delete" && !flags.ContainsKey("name"))
      throw new ArgumentException("Missing --name.");
  }

  static async Task ManageBackupsAsync(BlobBackups backups, string action, Func<string, string> option, CliTerminal ui, CancellationToken token)
  {
    var name = option("name");
    switch (action)
    {
      case null:
        var created = await backups.CreateAsync(name, bool.Parse(option("take-over") ?? "false"), token);
        ui.Done($"Created backup {created.Name}. Sent {FormatSize(created.SentBytes)} of {FormatSize(created.Size)}.");
        break;
      case "list":
        PrintBackups(await backups.ListAsync(token));
        break;
      case "verify":
        ui.Done(Verified(await backups.VerifyAsync(name, bool.Parse(option("remove-damaged") ?? "false"), token)));
        break;
      case "delete":
        await backups.DeleteAsync(name, token);
        ui.Done($"Deleted backup {name}");
        break;
    }
  }

  static async Task ReadBackupsAsync(BlobBackupLocation location, string action, Func<string, string> option, CliTerminal ui, CancellationToken token)
  {
    var name = option("name");
    switch (action)
    {
      case "list":
        PrintBackups(await location.ListAsync(token));
        break;
      case "verify":
        ui.Done(Verified(await location.VerifyAsync(name, bool.Parse(option("remove-damaged") ?? "false"), token)));
        break;
      case "delete":
        await location.DeleteAsync(name, token);
        ui.Done($"Deleted backup {name}");
        break;
    }
  }

  static string Verified(BlobBackup backup) => $"Backup {backup.Name} is complete. It restores {FormatSize(backup.Size)}.";

  static void PrintBackups(IReadOnlyList<BlobBackup> backups)
  {
    Console.WriteLine("NAME\tCREATED\tCONTAINERS\tBLOBS\tSIZE\tSENT\tDAMAGED");
    foreach (var backup in backups)
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
          $"{backup.Name}\t{backup.CreatedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\t{backup.Containers}\t{backup.Blobs}\t{backup.Size}\t{backup.SentBytes}\t{backup.IsDamaged}"));
  }

  internal static string FormatSize(long bytes)
  {
    string[] units = ["bytes", "KiB", "MiB", "GiB", "TiB"];
    var (value, unit) = ((double)bytes, 0);
    for (; value >= 1024 && unit < units.Length - 1; ++unit)
      value /= 1024;
    return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
  }
}
