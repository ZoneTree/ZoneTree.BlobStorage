using System.Globalization;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Collects what is wrong with a configuration, so that one attempt shows all of it.</summary>
internal sealed class ConfigProblems
{
  readonly List<string> found = [];

  internal void Add(string problem)
  {
    if (!found.Contains(problem))
      found.Add(problem);
  }

  /// <summary>Runs a check that throws, and keeps what it says.</summary>
  /// <param name="check">Checks one rule, or throws the lines of several.</param>
  /// <param name="prefix">Says what the check is about, if its messages do not.</param>
  internal void Check(Action check, string prefix = "")
  {
    try { check(); }
    catch (Exception error) when (IsInvalid(error))
    {
      foreach (var line in Cli.MessageOf(error).Split('\n'))
        Add(prefix + line);
    }
  }

  internal void Check(IEnumerable<Action> checks)
  {
    foreach (var check in checks)
      Check(check);
  }

  /// <summary>Reports a file that a setting names and that is not there.</summary>
  internal void CheckFile(string setting, string file, string root)
  {
    if (!string.IsNullOrWhiteSpace(file) && Path.GetFullPath(file, root) is var path && !File.Exists(path))
      Add($"{setting}: cannot find the file {path}.");
  }

  /// <exception cref="ArgumentException">There are problems. The message has a line for each.</exception>
  internal void ThrowIfAny()
  {
    if (found.Count != 0)
      throw new ArgumentException(string.Join('\n', found));
  }

  internal static bool IsInvalid(Exception error) => error is ArgumentException or FormatException or OverflowException;
}

/// <summary>Reads settings by the names of their flags. One that cannot be read is a problem, and keeps its current value.</summary>
/// <param name="get">The text of a setting; null if it is not given.</param>
/// <param name="problems">Takes what cannot be read.</param>
/// <param name="prefix">How the names start.</param>
internal sealed class SettingReader(Func<string, string> get, ConfigProblems problems, string prefix = "")
{
  internal ConfigProblems Problems => problems;

  internal string this[string name] => get(prefix + name);

  internal SettingReader Under(string start) => new(get, problems, prefix + start);

  internal T Read<T>(string name, T current, Func<string, T> parse)
  {
    if (this[name] is not { } text)
      return current;
    try { return parse(text); }
    catch (Exception error) when (ConfigProblems.IsInvalid(error))
    {
      problems.Add($"--{prefix}{name} received '{text}'. {Cli.MessageOf(error)}");
      return current;
    }
  }

  internal bool Switch(string name, bool current) => Read(name, current, static text =>
      bool.TryParse(text, out var value) ? value : throw new FormatException("Expected true or false."));

  internal int Number(string name, int current) => Read(name, current, Whole);

  internal static int Whole(string text) =>
      int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : throw new FormatException("Expected a whole number.");
}
