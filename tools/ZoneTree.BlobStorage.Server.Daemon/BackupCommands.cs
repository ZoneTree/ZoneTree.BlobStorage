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
    var source = new BackupConfig().WithLocation(Get("from"), name => Get("from-" + name));
    if (!source.HasLocation)
      throw new ArgumentException("Supply --from with a backup directory, or --from-server with --from-container and --from-user.");
    return source.Open(Environment.CurrentDirectory, () => env("ZTBLOBD_FROM_PASSWORD") ??
        (source.TlsClientCertificate != null || Console.IsInputRedirected ? null : Prompt($"Password of {source.User} on {source.Server}: ")));
  }

  static void ValidateBackupAction(string action, Dictionary<string, List<string>> flags)
  {
    if (action is not (null or "list" or "verify" or "delete"))
      throw new ArgumentException("Expected backup, backup list, backup verify or backup delete.");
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
    if (action == "delete")
      throw new ArgumentException("Delete backups through their server, which also reclaims their space.");
    if (option("remove-damaged") != null)
      throw new ArgumentException("Remove damaged contents through their server, which sends them again.");
    if (action == "list")
      PrintBackups(await location.ListAsync(token));
    else
      ui.Done(Verified(await location.VerifyAsync(option("name"), token)));
  }

  static string Verified(BlobBackup backup) => $"Backup {backup.Name} is complete. It restores {FormatSize(backup.Size)}.";

  static void PrintBackups(IReadOnlyList<BlobBackup> backups)
  {
    Console.WriteLine("NAME\tCREATED\tCONTAINERS\tBLOBS\tSIZE\tSENT\tDAMAGED");
    foreach (var backup in backups)
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
          $"{backup.Name}\t{backup.CreatedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\t{backup.Containers}\t{backup.Blobs}\t{backup.Size}\t{backup.SentBytes}\t{backup.IsDamaged}"));
  }

  static string FormatSize(long bytes)
  {
    string[] units = ["bytes", "KiB", "MiB", "GiB", "TiB"];
    var (value, unit) = ((double)bytes, 0);
    for (; value >= 1024 && unit < units.Length - 1; ++unit)
      value /= 1024;
    return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
  }
}
