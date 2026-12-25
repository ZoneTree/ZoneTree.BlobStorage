using System.Diagnostics;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static class Service
{
  const string Marker = "# Managed by ztblobd";

  internal static async Task<int> RunAsync(string action, string name, string directory)
  {
    if (string.IsNullOrEmpty(name) || !char.IsAsciiLetterOrDigit(name[0]) || name.Length > 100 ||
        name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
      throw new ArgumentException("Use letters, digits, dots, underscores or hyphens for the service name.");
    var unit = $"ztblobd-{name}.service";
    var units = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "systemd", "user");
    var path = Path.Combine(units, unit);
    if (action == "install")
    {
      if (!Cli.IsNative)
        throw new InvalidOperationException("Install from the published Native AOT executable.");
      var root = new DataRoot(directory);
      root.ReadConfig();
      if (!root.IsInitialized)
        throw new InvalidDataException("Initialize the server first.");
      Directory.CreateDirectory(units);
      using var template = new StreamReader(typeof(Service).Assembly.GetManifestResourceStream("ztblobd.service"));
      var lines = template.ReadToEnd().Split('\n').Where(line => !line.StartsWith("User=") && !line.StartsWith("Group=")
          && !line.StartsWith("StateDirectory") && !line.StartsWith("Protect") && !line.StartsWith("Private")
          && !line.StartsWith("Restrict") && !line.StartsWith("LockPersonality"));
      var text = string.Join('\n', lines).Replace("multi-user.target", "default.target")
          .Replace("/usr/local/bin/ztblobd run --data /var/lib/ztblobd-manual", $"{Quote(Environment.ProcessPath)} run --data {Quote(root.Root)}");
      using (var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
      {
        output.WriteLine(Marker);
        output.Write(text);
      }
      if (await ControlAsync("daemon-reload") != 0)
        return 1;
      return await ControlAsync("enable", unit);
    }
    if (action != "uninstall")
      return await ControlAsync(action, unit);
    if (File.ReadLines(path).FirstOrDefault() != Marker)
      throw new InvalidOperationException("The service file is not managed by ztblobd.");
    if (await ControlAsync("disable", "--now", unit) != 0)
      return 1;
    File.Delete(path);
    return await ControlAsync("daemon-reload");
  }

  static string Quote(string value)
  {
    if (value.Any(char.IsControl))
      throw new ArgumentException("Invalid control character in a service path.");
    return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%").Replace("$", "$$") + "\"";
  }

  static async Task<int> ControlAsync(params string[] args)
  {
    var start = new ProcessStartInfo("systemctl") { UseShellExecute = false, ArgumentList = { "--user", "--no-pager" } };
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    using var process = Process.Start(start);
    await process.WaitForExitAsync();
    return process.ExitCode;
  }
}
