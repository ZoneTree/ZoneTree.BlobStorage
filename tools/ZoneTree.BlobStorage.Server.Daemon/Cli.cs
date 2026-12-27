using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Without a command, run the configured server or welcome a first-time terminal user.</summary>
internal static partial class Cli
{
  public static string Version { get; } = VersionOf(typeof(Cli).Assembly);

  // PublishAot also disables dynamic code in a normal build, whose launcher still needs ztblobd.dll.
  public static bool IsNative
  {
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty Location identifies the standalone executable.")]
    get => !RuntimeFeature.IsDynamicCodeSupported && typeof(Cli).Assembly.Location.Length == 0;
  }

  // Use the same executable for copyable examples. A PATH invocation may be from any working directory.
  public static string Executable { get; } = Invocation();

  public static string Elevate => OperatingSystem.IsWindows() ? "" : "sudo ";

  // sudo replaces PATH with its secure_path, which holds system directories only. A name found through a per-user
  // directory, such as ~/.dotnet/tools, needs its full path.
  static readonly string[] SudoPath = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin", "/snap/bin"];

  /// <summary>
  /// This executable for a command that needs administrator rights: on Linux, sudo and the executable as
  /// sudo finds it.
  /// </summary>
  public static string Elevated { get; } = OperatingSystem.IsWindows() ? Executable : "sudo " +
      SudoInvocation(Executable, Environment.ProcessPath, File.Exists);

  public static string SudoInvocation(string executable, string processPath, Func<string, bool> exists)
  {
    if (executable != "ztblobd" || processPath == null)
      return executable;
    // A .NET tool runs from its store. Its command is the link beside the store, which tool updates keep.
    var store = processPath.IndexOf("/.store/zonetree.blobstorage.server.daemon/", StringComparison.OrdinalIgnoreCase);
    var file = store > 0 && exists(processPath[..store] + "/ztblobd") ? processPath[..store] + "/ztblobd" : processPath;
    if (Path.GetFileName(file) != "ztblobd")
      return executable;
    return SudoPath.Contains(Path.GetDirectoryName(file)) ? executable : Quote(file);
  }

  /// <summary>Whether a command that needs root can offer to run this executable again through sudo.</summary>
  public static bool CanRunWithSudo => OperatingSystem.IsLinux() && IsNative && Environment.ProcessPath != null &&
      File.Exists("/usr/bin/sudo");

  /// <summary>
  /// Runs this executable again with the same arguments through sudo, on this terminal: sudo asks for the password,
  /// then the command and its prompts continue as root. Returns its exit code.
  /// </summary>
  public static int RunWithSudo(string[] args)
  {
    var start = new ProcessStartInfo("/usr/bin/sudo") { UseShellExecute = false };
    start.ArgumentList.Add("--");
    start.ArgumentList.Add(Environment.ProcessPath);
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    // Ctrl+C reaches both processes. The elevated one handles it; this one waits for it to end.
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);
    using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, context => context.Cancel = true);
    using var process = Process.Start(start);
    process.WaitForExit();
    return process.ExitCode;
  }

  static string Invocation()
  {
    var file = Environment.ProcessPath;
    // A native .NET tool may be a symlink into a version-specific package directory.
    var separator = Path.DirectorySeparatorChar;
    if (file?.Contains($"{separator}.store{separator}zonetree.blobstorage.server.daemon{separator}", StringComparison.OrdinalIgnoreCase) == true)
      return "ztblobd";
    if (OperatingSystem.IsWindows())
    {
      if (file == null || !Path.GetFileName(file).Equals("ztblobd.exe", StringComparison.OrdinalIgnoreCase))
        return "ztblobd";
      if (file.Equals(Path.GetFullPath("ztblobd.exe"), StringComparison.OrdinalIgnoreCase))
        return @".\ztblobd.exe";
      if (Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
          .Contains(Path.GetDirectoryName(file), StringComparer.OrdinalIgnoreCase) == true)
        return "ztblobd";
      return "& " + Quote(file);
    }
    if (file == null || Path.GetFileName(file) != "ztblobd")
      return "ztblobd";
    if (file == Path.GetFullPath("ztblobd"))
      return "./ztblobd";
    if (Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator).Contains(Path.GetDirectoryName(file)) == true)
      return "ztblobd";
    var relative = Path.GetRelativePath(Environment.CurrentDirectory, file);
    return Quote(relative.StartsWith("../", StringComparison.Ordinal) ? file : "./" + relative);
  }

  /// <summary>A value as an argument of the shell: PowerShell on Windows.</summary>
  public static string Quote(string value) =>
      value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:@=".Contains(c) || c == '\\' && OperatingSystem.IsWindows())
          ? value : OperatingSystem.IsWindows() ? "'" + value.Replace("'", "''") + "'" : "'" + value.Replace("'", "'\\''") + "'";

  /// <summary>The command of the arguments: their first word, or <c>run</c>.</summary>
  public static string CommandOf(string[] args)
  {
    var first = args.FirstOrDefault(arg => arg != "--no-color");
    return first != null && (!first.StartsWith('-') || first is "--version" or "--help" or "-h") ? first : "run";
  }

  /// <param name="args">The arguments.</param>
  /// <param name="environment">Reads an environment variable.</param>
  /// <param name="stop">Stops <c>run</c>, which drains first.</param>
  /// <param name="ready">Called once <c>run</c> serves.</param>
  public static async Task<int> RunAsync(string[] args, Func<string, string> environment, CancellationToken stop, Action ready = null)
  {
    var noColor = args is ["--no-color", ..];
    if (noColor)
      args = args.SkipWhile(arg => arg == "--no-color").ToArray();
    var command = CommandOf(args);
    var rest = args.Length > 0 && args[0] == command ? args[1..] : args;
    if (command is "init" or "run" or "user" or "backup" or "drain" or "restore" or "sync-wal" or "checkpoint" or "compact" or "maintenance")
    {
      string action = null;
      string target = null;
      if (command is "user" or "maintenance" or "backup" && rest.Length > 0 && !rest[0].StartsWith('-'))
      {
        action = rest[0];
        rest = rest[1..];
        if (command == "user" && rest.Length > 0 && !rest[0].StartsWith('-'))
        {
          target = rest[0];
          rest = rest[1..];
        }
      }
      var options = LocalOptions(command, action);
      var parsed = TryParseFlags(rest, options, out var flags, out var error, allowFlagValues: false);
      var terminal = CliTerminal.ConsoleTerminal(false, noColor || flags.ContainsKey("no-color"), environment);
      if (!parsed)
        return terminal.Failure(command, error, 2);
      if (flags.ContainsKey("help"))
        return terminal.Help(command);
      if (args.Length == 0 && !File.Exists("ztblobd.json") && environment("ZTBLOBD_CONFIG") == null &&
          environment("ZTBLOBD_DATA_ROOT") == null)
      {
        terminal.Welcome();
        return 0;
      }
      return await LocalAsync(command, flags, environment, stop, terminal, action, target, ready).ConfigureAwait(false);
    }

    noColor |= rest.Contains("--no-color");
    var ui = CliTerminal.ConsoleTerminal(false, noColor, environment);
    switch (command)
    {
      case "blob" or "container":
        return await BlobAsync(command, [.. rest.Where(static arg => arg != "--no-color")], environment, ui, stop).ConfigureAwait(false);
      case "--version":
      case "version":
        if (rest.Any(arg => arg is "-h" or "--help"))
          return ui.Help("version");
        ui.VersionInfo(VersionOf(typeof(ZoneTreeBlobServer).Assembly), VersionOf(typeof(ZoneTreeFactory<byte[], byte[]>).Assembly));
        // Updating the tool leaves installed instances as they were: point out those it would upgrade.
        if (ui.Interactive)
          ServiceCommand.NoteOlderInstances(ui);
        return 0;
      case "protect-password":
        return ProtectPassword(rest, ui);
      case "--help":
      case "-h":
      case "help":
        return ui.Help(rest.FirstOrDefault(arg => arg != "--no-color"));
      case "instances" or "install" or "uninstall" or "upgrade" or "start" or "stop" or "restart" or "status" or "logs"
          or "enable" or "disable" or "autostart":
        if (rest.Contains("--user-service"))
          return await UserServiceAsync(command, rest, ui).ConfigureAwait(false);
        return ServiceCommand.Run(command, rest, environment, noColor: noColor);
      default:
        return ui.Failure(null, $"Unknown command '{command}'.", 2);
    }
  }

  internal static int ProtectPassword(string[] args, CliTerminal ui, Func<ServiceInstance, IServiceHost> hostFor = null)
  {
    const string command = "protect-password";
    var files = new List<string>();
    if (!TryParseFlags(args, [("for", false, false), ("replace", true, false), ("no-color", true, false)], out var flags, out var error, allowFlagValues: false, files))
      return ui.Failure(command, error, 2);
    if (flags.ContainsKey("help"))
      return ui.Help(command);
    if (files is not [{ Length: > 0 } file])
      return ui.Failure(command, "Supply the name of one file.", 2);
    try
    {
      var replace = flags.TryGetValue("replace", out var text) && bool.Parse(text.Single());
      var directory = Path.GetDirectoryName(Path.GetFullPath(file));
      ServiceUnit service = null;
      ServiceAccount account = null;
      if (flags.TryGetValue("for", out var names))
      {
        var name = names.Single();
        var host = ServiceInstance.Valid(name) ? (hostFor ?? ServiceCommand.HostFor)(new ServiceInstance(name)) : null;
        service = OperatingSystem.IsWindows() ? host?.Read(preview: true) : null;
        if (OperatingSystem.IsLinux() && host is LinuxHost linux && Path.Exists(linux.UnitPath))
        {
          service = ServiceUnit.Read(host.Instance, linux.UnitPath, requireManaged: false)
              ?? throw new IOException($"{linux.UnitPath} is a manual or edited unit, so its account is not certain. Run this command as that account instead, without --for.");
          account = linux.PasswordFileAccount(service, Path.GetFullPath(file));
        }
        if (service == null)
          return ui.Failure(command, $"Instance {name} is not installed.", example: $"{Executable} instances");
        if (!Environment.IsPrivilegedProcess && Environment.UserName != service.User)
          return ui.NeedsAdministrator(command, args, $"The service {host.Instance.Name} runs as {service.User}. Only an administrator can make a password file for that account.");
      }
      // The one as root looks for the file, as this one may not even see it.
      if (OperatingSystem.IsLinux() && !Environment.IsPrivilegedProcess && DataDirectory.IsClosedToUs(directory))
        return ui.NeedsAdministrator(command, args,
            $"You cannot write to {directory}{(service == null && DataDirectory.OwnerName(directory) is { } owner ? $", which belongs to {owner}. As administrator, the password file is made for that account" : "")}.");
      if (Path.Exists(file) && !replace)
        return ui.Failure(command, $"{file} exists. Add --replace to replace it.");
      var password = ReadPassword("Password to store: ");
      if (!PasswordFile.IsValid(password))
        return ui.Failure(command, "Supply a single non-empty password line.", 2);
      if (OperatingSystem.IsWindows())
      {
        PasswordFile.WriteForWindows(file, password, replace, service == null ? null : WindowsAccount.Sid(service.User));
        ui.Done(service == null ? $"Stored the password in {file}, encrypted by Windows for your account on this machine"
            : $"Stored the password in {file}, encrypted by Windows for this machine. Only {service.User} and administrators can read the file");
        return 0;
      }
      if (!OperatingSystem.IsLinux())
        throw new PlatformNotSupportedException("Encrypted password files require Linux or Windows.");
      var problem = PasswordFile.Write(file, password, replace, account);
      ui.Done($"Stored the password in {file}, encrypted {(problem == null ? "by systemd for " + (service?.User ?? "the owner of the file") + " on" : "with the ID of")} this machine");
      if (problem != null)
        ui.Note($"systemd could not encrypt it, which would be stronger. {problem}");
      return 0;
    }
    catch (Exception failure) { return ui.Failure(command, failure.Message, failure is FormatException ? 2 : 1); }
  }

  static string ReadPassword(string prompt)
  {
    if (Console.IsInputRedirected)
      return Console.ReadLine();
    var first = Prompt(prompt);
    var second = Prompt("Again: ");
    if (first == second)
      return first;
    Console.Error.WriteLine("The passwords differ.");
    return null;
  }

  internal static string Prompt(string prompt) => Prompt(prompt, Console.Out);

  static string Prompt(string prompt, TextWriter output)
  {
    output.Write(prompt);
    var password = new StringBuilder();
    while (true)
    {
      var key = Console.ReadKey(intercept: true);
      if (key.Key == ConsoleKey.Enter)
        break;
      if (key.Key == ConsoleKey.Backspace)
      {
        if (password.Length > 0)
          --password.Length;
      }
      else if (!char.IsControl(key.KeyChar))
        password.Append(key.KeyChar);
    }
    output.WriteLine();
    return password.ToString();
  }

  /// <summary>
  /// Reads <c>--name value</c> and <c>--name=value</c>; a switch stands alone (true) or takes <c>=false</c>; a list
  /// flag may repeat. Unknown flags are errors, and so are other words unless <paramref name="words"/> takes them.
  /// </summary>
  public static bool TryParseFlags(string[] args, IEnumerable<(string Flag, bool IsSwitch, bool IsList)> known,
      out Dictionary<string, List<string>> flags, out string error, bool allowFlagValues = true, List<string> words = null)
  {
    var kinds = known.ToDictionary(k => k.Flag, k => (k.IsSwitch, k.IsList), StringComparer.Ordinal);
    flags = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    error = null;
    for (var i = 0; i < args.Length; ++i)
    {
      var arg = args[i];
      // Values are consumed by their option below, so a literal -h or --help stays a value.
      if (arg is "-h" or "--help")
      {
        flags["help"] = ["true"];
        continue;
      }
      if (words != null && (arg == "-" || !arg.StartsWith('-')))
      {
        words.Add(arg);
        continue;
      }
      if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length == 2)
      {
        error = $"'{arg}' is not a flag.";
        return false;
      }
      var equals = arg.IndexOf('=');
      var name = equals < 0 ? arg[2..] : arg[2..equals];
      if (!kinds.TryGetValue(name, out var kind))
      {
        error = $"unknown flag --{name}.";
        return false;
      }
      string value;
      if (equals >= 0)
        value = arg[(equals + 1)..];
      else if (kind.IsSwitch)
        value = "true";
      else if (i + 1 < args.Length && (allowFlagValues || !args[i + 1].StartsWith("--", StringComparison.Ordinal)))
        value = args[++i];
      else
      {
        error = $"--{name} needs a value.";
        return false;
      }
      if (!flags.TryGetValue(name, out var values))
        flags[name] = values = [];
      if (!kind.IsList)
        values.Clear();
      values.Add(value);
    }
    return true;
  }

  static string VersionOf(Assembly assembly)
  {
    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString() ?? "unknown";
    // The commit the build adds after '+' says more than a user needs here.
    var plus = version.IndexOf('+');
    return plus < 0 ? version : version[..plus];
  }
}
