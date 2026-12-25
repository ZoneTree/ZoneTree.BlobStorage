using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  /// <summary>The administrator's password from the terminal, without echo, typed twice; or a line of redirected input.</summary>
  static string ReadPassword(string user)
  {
    if (Console.IsInputRedirected)
      return Console.ReadLine();
    var first = Prompt($"Password for {user}: ");
    var second = Prompt("Again: ");
    if (first == second)
      return first;
    Console.Error.WriteLine("The passwords differ.");
    return null;
  }

  internal static string Prompt(string prompt)
  {
    Console.Write(prompt);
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
    Console.WriteLine();
    return password.ToString();
  }

  /// <summary>
  /// Reads <c>--name value</c> and <c>--name=value</c>; a switch stands alone (true) or takes <c>=false</c>; a list
  /// flag may repeat. Unknown flags and stray words are errors.
  /// </summary>
  public static bool TryParseFlags(string[] args, IEnumerable<(string Flag, bool IsSwitch, bool IsList)> known,
      out Dictionary<string, List<string>> flags, out string error, bool allowFlagValues = true)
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
}
