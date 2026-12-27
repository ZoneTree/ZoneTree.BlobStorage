using System.Globalization;
using System.Text;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Runs one command on blobs or containers over a connection.</summary>
/// <param name="client">The connection.</param>
/// <param name="encryption">The keys of encrypted containers; null for none.</param>
/// <param name="words">The arguments besides the options.</param>
/// <param name="option">Reads an option; null if it was not given.</param>
/// <param name="metadata">The metadata entries of an upload, as <c>name=value</c>.</param>
/// <param name="command">The command, for its errors.</param>
/// <param name="ui">The terminal.</param>
internal sealed partial class BlobSession(ZoneTreeBlobClient client, BlobEncryptionOptions encryption, List<string> words, Func<string, string> option,
    List<string> metadata, string command, CliTerminal ui)
{
  // The metadata entry that every encrypted blob has.
  const string EncryptionEntry = "zonetree-encryption";
  const int DeletedAtOnce = 1000;

  bool Has(string name) => bool.Parse(option(name) ?? "false");

  async Task<IBlobContainer> OpenAsync(string name, CancellationToken token)
  {
    var container = await client.GetContainerAsync(name, token);
    return encryption == null ? container : container.WithEncryption(encryption);
  }

  /// <summary>Stops before encrypted bytes pass for the contents, or a new name makes them useless, as they open only under their own.</summary>
  void RequireKey(BlobProperties properties)
  {
    if (encryption == null && properties.Metadata.ContainsKey(EncryptionEntry))
      throw new BlobDecryptionException($"Blob '{properties.Name}' is encrypted. Supply its key with --key-file.");
  }

  static Task<BlobProperties> PropertiesAsync(IBlobContainer container, string name, string version, CancellationToken token)
      => version == null ? container.GetPropertiesAsync(name, token) : container.GetPropertiesAsync(name, version, token);

  /// <summary>Text from a blob without the control characters that could change the terminal or break a line.</summary>
  internal static string Printable(string text) => text == null || !text.Any(char.IsControl) ? text
      : string.Concat(text.Select(static c => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString()));

  static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
  static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);

  // Blobs.

  internal async Task<int> ListAsync(CancellationToken token)
  {
    var path = BlobPath.Parse(words[0]);
    if (Has("recursive") && Has("versions"))
      throw new ArgumentException("--versions lists every folder already. Leave --recursive out.");
    var container = await OpenAsync(path.Container, token);
    // One write for many lines, as a listing can have millions.
    var lines = new StringBuilder();
    void Line(string line)
    {
      lines.Append(line).Append('\n');
      if (lines.Length > 32 * 1024)
        Flush();
    }
    void Flush()
    {
      Console.Out.Write(lines);
      lines.Clear();
    }
    void Blob(BlobItem blob) => Line($"{Time(blob.LastModified)}  {Number(blob.Size),13}  {Printable(blob.Name)}");
    if (Has("versions"))
    {
      Line($"{"MODIFIED",-20}  {"SIZE",13}  {"STATE",-8}  {"VERSION",-32}  NAME");
      await foreach (var item in container.EnumerateVersionsAsync(path.Name, token))
        Line($"{Time(item.LastModified)}  {(item.IsDeleteMarker ? "-" : Number(item.Size)),13}  " +
            $"{(item.IsDeleteMarker ? "deleted" : item.IsCurrent ? "current" : "earlier"),-8}  {item.VersionTag,-32}  {Printable(item.Name)}");
    }
    else
    {
      Line($"{"MODIFIED",-20}  {"SIZE",13}  NAME");
      if (Has("recursive"))
        await foreach (var blob in container.EnumerateAsync(path.Name, token))
          Blob(blob);
      else
        for (string next = null; ;)
        {
          var page = await container.ListAsync(new() { Prefix = path.Name, Delimiter = "/", ContinuationToken = next }, token);
          foreach (var folder in page.Prefixes)
            Line($"{"-",-20}  {"-",13}  {Printable(folder)}");
          foreach (var blob in page.Blobs)
            Blob(blob);
          if ((next = page.ContinuationToken) == null)
            break;
        }
    }
    Flush();
    return 0;
  }

  internal async Task<int> ShowAsync(CancellationToken token)
  {
    var path = BlobPath.ParseBlob(words[0]);
    var blob = await PropertiesAsync(await OpenAsync(path.Container, token), path.Name, option("version"), token);
    ui.Row("Blob", Printable(path.ToString()));
    ui.Row("Size", $"{Number(blob.Size)} ({Cli.FormatSize(blob.Size)})");
    ui.Row("Content type", Printable(blob.ContentType) ?? "none");
    ui.Row("Created", Time(blob.CreatedAt));
    ui.Row("Modified", Time(blob.LastModified));
    ui.Row("Version", blob.VersionTag);
    ui.Row("Checksum", blob.Checksum);
    foreach (var (name, value) in blob.Metadata.Where(static entry => entry.Key != EncryptionEntry).OrderBy(static entry => entry.Key, StringComparer.Ordinal))
      ui.Row("Metadata", $"{Printable(name)}={Printable(value)}");
    if (blob.Metadata.ContainsKey(EncryptionEntry))
      ui.Note("The blob is encrypted. Supply its key with --key-file to see its own size, content type and metadata.");
    return 0;
  }

  internal async Task<int> CopyAsync(CancellationToken token)
  {
    var from = BlobPath.ParseBlob(words[0]);
    var to = BlobPath.Parse(words[1]).For(from.Name);
    var source = await OpenAsync(from.Container, token);
    RequireKey(await PropertiesAsync(source, from.Name, option("version"), token));
    var target = to.Container == from.Container ? source : await OpenAsync(to.Container, token);
    var copy = await target.CopyAsync(from.Name, to.Name, new() { SourceContainer = from.Container, SourceVersionTag = option("version") }, token);
    ui.Done($"Copied to {Printable(to.ToString())}, {Cli.FormatSize(copy.Size)}");
    return 0;
  }

  internal async Task<int> RenameAsync(CancellationToken token)
  {
    var from = BlobPath.ParseBlob(words[0]);
    var to = BlobPath.Parse(words[1]).For(from.Name);
    if (to.Container != from.Container)
      throw new ArgumentException("A blob keeps its container when it is renamed. Copy it to the other one, then delete it here.");
    var container = await OpenAsync(from.Container, token);
    RequireKey(await container.GetPropertiesAsync(from.Name, token));
    await container.RenameAsync(from.Name, to.Name, cancellationToken: token);
    ui.Done($"Renamed to {Printable(to.ToString())}");
    return 0;
  }

  internal async Task<int> RestoreAsync(CancellationToken token)
  {
    var path = BlobPath.ParseBlob(words[0]);
    var version = option("version") ?? throw new ArgumentException("Missing --version. Find it with blob list --versions.");
    await (await OpenAsync(path.Container, token)).RestoreVersionAsync(path.Name, version, cancellationToken: token);
    ui.Done($"Restored {Printable(path.ToString())}");
    return 0;
  }

  internal async Task<int> DeleteAsync(CancellationToken token)
  {
    var recursive = Has("recursive");
    var paths = words.ConvertAll(BlobPath.Parse);
    foreach (var path in paths.Where(path => path.IsFolder && !recursive))
      throw new ArgumentException($"'{path}' is a folder. Add --recursive to delete every blob in it.");
    if (option("version") is { } version)
    {
      if (recursive || paths.Count != 1)
        throw new ArgumentException("--version deletes one version of one blob.");
      if (!await (await OpenAsync(paths[0].Container, token)).DeleteVersionAsync(paths[0].Name, version, token))
        throw new BlobNotFoundException($"Blob '{paths[0]}' has no such version.");
      ui.Done($"Deleted a version of {Printable(paths[0].ToString())}");
      return 0;
    }
    if (recursive && ui.Interactive &&
        !ui.Confirm($"Delete every blob in {string.Join(", ", paths.Select(static path => Printable($"{path.Container}/{path.Folder}")))}?", yes: false))
      return 1;
    var deleted = 0L;
    var missing = new List<BlobPath>();
    foreach (var path in paths)
    {
      var container = await OpenAsync(path.Container, token);
      if (!recursive)
      {
        if (await container.DeleteAsync(path.Name, cancellationToken: token))
          ++deleted;
        else
          missing.Add(path);
        continue;
      }
      await foreach (var batch in container.EnumerateAsync(path.Folder, token).Select(static blob => blob.Name).Chunk(DeletedAtOnce).WithCancellation(token))
        deleted += (await container.DeleteManyAsync(batch, token)).Count(static result => result);
    }
    if (deleted != 0 || missing.Count == 0)
      ui.Done($"Deleted {Count(deleted, "blob")}");
    return missing.Count == 0 ? 0 : throw new BlobNotFoundException($"There is no blob {string.Join(", ", missing.Select(static path => $"'{Printable(path.ToString())}'"))}.");
  }

  static string Count(long number, string thing) => $"{number.ToString("N0", CultureInfo.InvariantCulture)} {thing}{(number == 1 ? "" : "s")}";

  // Containers.

  internal async Task<int> ListContainersAsync(CancellationToken token)
  {
    foreach (var name in await client.GetContainerNamesAsync(token))
      Console.WriteLine(name);
    return 0;
  }

  internal async Task<int> CreateContainerAsync(CancellationToken token)
  {
    // The commands take what follows a slash for the name of a blob.
    if (words[0].Contains('/'))
      throw new ArgumentException("Choose a container name without a slash.");
    await client.CreateContainerAsync(words[0], new() { Versioning = Has("versioning") }, token);
    ui.Done($"Created container {words[0]}");
    return 0;
  }

  internal async Task<int> ShowContainerAsync(CancellationToken token)
  {
    var properties = await client.GetContainerPropertiesAsync(words[0], token);
    var statistics = await (await client.GetContainerAsync(words[0], token)).GetStatisticsAsync(token);
    static string YesNo(bool value) => value ? "yes" : "no";
    ui.Row("Container", words[0]);
    ui.Row("Blobs", $"{Number(statistics.Blobs)}, {Cli.FormatSize(statistics.Bytes)}");
    ui.Row("Versioning", YesNo(properties.Versioning));
    ui.Row("Older versions", $"{Number(statistics.Versions)}, {Cli.FormatSize(statistics.VersionBytes)}");
    if (properties.Quota?.MaximumBytes is { } bytes)
      ui.Row("Size limit", Cli.FormatSize(bytes));
    if (properties.Quota?.MaximumBlobs is { } blobs)
      ui.Row("Blob limit", Number(blobs));
    ui.Row("In backups", YesNo(!properties.ExcludedFromBackups));
    try
    {
      var permissions = await client.GetContainerPermissionsAsync(words[0], token);
      ui.Row("Everyone", permissions.Everyone.ToString());
      foreach (var (name, granted) in permissions.Principals.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        ui.Row("User", $"{name}: {granted}");
    }
    catch (UnauthorizedAccessException) { } // Only who administers the container sees them.
    return 0;
  }

  internal async Task<int> GrantAsync(CancellationToken token)
  {
    var everyone = Has("everyone");
    if (words.Count != (everyone ? 2 : 3))
      throw new ArgumentException(everyone ? "With --everyone, leave the user out." : "Supply the user and the permissions, or add --everyone.");
    var granted = BlobPermissions.None;
    foreach (var name in words[^1].Split(',', StringSplitOptions.TrimEntries))
      granted |= name.ToLowerInvariant() switch
      {
        "read" => BlobPermissions.Read,
        "write" => BlobPermissions.Write,
        "administer" => BlobPermissions.Administer,
        "all" => BlobPermissions.All,
        "none" => BlobPermissions.None,
        _ => throw new ArgumentException($"'{name}' is not a permission. Use read, write and administer with commas between them, or all, or none.")
      };
    var current = await client.GetContainerPermissionsAsync(words[0], token);
    if (everyone)
      current = current with { Everyone = granted };
    else
    {
      var principals = new Dictionary<string, BlobPermissions>(current.Principals, StringComparer.Ordinal) { [words[1]] = granted };
      if (granted == BlobPermissions.None)
        principals.Remove(words[1]);
      current = current with { Principals = principals };
    }
    await client.SetContainerPermissionsAsync(words[0], current, token);
    ui.Done($"{(everyone ? "Everyone" : words[1])} now has {(granted == BlobPermissions.None ? "no permission of its own" : granted)} on {words[0]}");
    return 0;
  }

  internal async Task<int> DeleteContainerAsync(CancellationToken token)
  {
    var statistics = await (await client.GetContainerAsync(words[0], token)).GetStatisticsAsync(token);
    if (statistics.Blobs + statistics.Versions != 0)
    {
      var held = $"{Count(statistics.Blobs, "blob")} and {Count(statistics.Versions, "earlier version")}";
      if (!Has("recursive"))
        throw new InvalidOperationException($"Container {words[0]} has {held}. Add --recursive to delete them too.");
      if (ui.Interactive && !ui.Confirm($"Delete container {words[0]} with {held}?", yes: false))
        return 1;
    }
    await client.DeleteContainerAsync(words[0], token);
    ui.Done($"Deleted container {words[0]}");
    return 0;
  }
}
