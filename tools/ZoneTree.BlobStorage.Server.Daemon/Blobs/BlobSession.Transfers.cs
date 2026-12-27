using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal sealed partial class BlobSession
{
  const int TransfersAtOnce = 16;
  const int CopyBufferSize = 1024 * 1024;
  const int FileTypeMask = 0xf000, RegularFile = 0x8000;
  readonly Lock screen = new();
  long bytes, done, skipped, failed;

  /// <summary>An error of one file, which does not stop the others.</summary>
  sealed class FileException(string message) : IOException(message);

  /// <summary>Whether an error concerns one blob or file. After any other one, such as a lost connection, the others would fail too.</summary>
  static bool ConcernsOne(Exception error) => error is FileException or ArgumentException or BlobNotFoundException or BlobConditionFailedException
      or BlobCorruptionException or BlobDecryptionException;

  /// <summary>
  /// Moves blobs, several at once, and says how it went. Ctrl+C stops it and leaves nothing half done. Without
  /// <paramref name="several"/>, an error of the only one is that of the command.
  /// </summary>
  /// <param name="items">What to move.</param>
  /// <param name="several">Whether there may be more than one.</param>
  /// <param name="verb">What is done to them, for the messages.</param>
  /// <param name="nameOf">Names one in an error.</param>
  /// <param name="move">Moves one. Returns false if it was there already.</param>
  /// <param name="quiet">Whether standard output has the content of a blob, so no message goes there.</param>
  /// <param name="token">Stops it.</param>
  async Task<int> TransferAsync<T>(IAsyncEnumerable<T> items, bool several, string verb, Func<T, string> nameOf, Func<T, CancellationToken, Task<bool>> move,
      bool quiet, CancellationToken token)
  {
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    void Stop(PosixSignalContext context)
    {
      // A second one ends the process at once.
      context.Cancel = !stop.IsCancellationRequested;
      stop.Cancel();
    }
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    var work = Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = TransfersAtOnce, CancellationToken = stop.Token }, async (item, cancel) =>
    {
      try
      {
        if (await move(item, cancel))
          Interlocked.Increment(ref done);
        else
          Interlocked.Increment(ref skipped);
      }
      catch (Exception error) when (several && ConcernsOne(error))
      {
        Interlocked.Increment(ref failed);
        Report($"{nameOf(item)}: {Cli.MessageOf(error)}");
      }
    });
    if (ui.Interactive && !quiet)
      while (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None)) != work)
        lock (screen)
          ui.Progress($"{verb} {Progress(several)}");
    try { await work; }
    catch (Exception) when (several && done != 0)
    {
      Report($"{verb} {Progress(several)} before it stopped. Repeat the command with --skip-existing to go on.");
      throw;
    }
    finally
    {
      if (ui.Interactive && !quiet)
        ui.Progress(null);
    }
    if (!quiet)
      ui.Done(skipped == 0 ? $"{verb} {Progress(several)}" : $"{verb} {Progress(several)}. Skipped {Count(skipped, "file")} that existed");
    return failed == 0 ? 0 : ui.Failure(command, $"{Count(failed, "file")} failed.");
  }

  string Progress(bool several)
  {
    var size = Cli.FormatSize(Interlocked.Read(ref bytes));
    return several ? $"{Count(Interlocked.Read(ref done), "file")}, {size}" : size;
  }

  void Report(string message)
  {
    lock (screen)
    {
      if (ui.Interactive)
        ui.Progress(null);
      Console.Error.WriteLine($"ztblobd {command}: {Printable(message)}");
    }
  }

  void Meter(int count) => Interlocked.Add(ref bytes, count);

  // Uploads.

  internal async Task<int> UploadAsync(CancellationToken token)
  {
    var target = BlobPath.Parse(words[^1]);
    var sources = words[..^1];
    var entries = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var entry in metadata)
      if (entry.IndexOf('=') is not (> 0 and var equals) || !entries.TryAdd(entry[..equals], entry[(equals + 1)..]))
        throw new ArgumentException($"'{entry}' is not a new metadata entry such as team=support.");
    var skipExisting = Has("skip-existing");
    var options = new BlobUploadOptions
    {
      ContentType = option("content-type"), Metadata = entries, Conditions = skipExisting ? BlobConditions.CreateOnly : null
    };
    var several = sources.Count != 1 || Directory.Exists(sources[0]);
    if (sources.Contains("-") && (several || target.IsFolder))
      throw new ArgumentException("Standard input is one blob. Give it a full name, such as media/report.pdf.");
    foreach (var source in sources.Where(static source => source != "-" && !Path.Exists(source)))
      throw new FileNotFoundException($"There is no file or directory {source}.");
    var container = await OpenAsync(target.Container, token);

    IEnumerable<(string File, string Name)> Files()
    {
      if (!several)
      {
        yield return (sources[0], target.For(Path.GetFileName(sources[0])).Name);
        yield break;
      }
      // Two sources can have files with the same name, and one would silently replace the other.
      var taken = sources.Count == 1 ? null : new HashSet<string>(StringComparer.Ordinal);
      foreach (var file in sources.SelectMany(source => Directory.Exists(source) ? Walk(source, target.Folder) : [(source, target.Folder + Path.GetFileName(source))]))
      {
        if (taken?.Add(file.Item2) == false)
          throw new ArgumentException($"Two of the files would become {Printable(file.Item2)}. Upload their directories to different folders.");
        yield return file;
      }
    }

    return await TransferAsync(Files().ToAsyncEnumerable(), several, "Uploaded", static file => file.File, async (file, cancel) =>
    {
      if (skipExisting && await ExistsAsync(container, file.Name, cancel))
        return false;
      await using var content = file.File == "-" ? Console.OpenStandardInput() : OpenSource(file.File, onlyRegular: several && !sources.Contains(file.File));
      try { await container.UploadAsync(file.Name, new MeteredStream(content, Meter), options, cancel); }
      catch (BlobConditionFailedException) when (skipExisting) { return false; } // It came in between.
      return true;
    }, quiet: false, token);
  }

  static async Task<bool> ExistsAsync(IBlobContainer container, string name, CancellationToken token)
  {
    try { await container.GetPropertiesAsync(name, token); }
    catch (BlobNotFoundException) { return false; }
    return true;
  }

  /// <summary>The files below a directory, with their names below a folder. It does not follow links to other directories.</summary>
  static IEnumerable<(string File, string Name)> Walk(string directory, string folder)
      => new FileSystemEnumerable<string>(directory, static (ref entry) => entry.ToSpecifiedFullPath(),
          new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
      {
        ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory || IsLink(ref entry),
        ShouldRecursePredicate = static (ref entry) => !IsLink(ref entry)
      }.Select(file => (file, folder + Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/')));

  static bool IsLink(ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

  static bool IsRegular(string path)
  {
    if (!OperatingSystem.IsLinux())
      return File.Exists(path) && new FileInfo(path).LinkTarget == null;
    using var handle = DataDirectory.Open(path, metadataOnly: true);
    return (DataDirectory.Status(handle).Mode & FileTypeMask) == RegularFile;
  }

  /// <summary>Opens a file to upload.</summary>
  /// <param name="path">The file.</param>
  /// <param name="onlyRegular">Whether to refuse links, pipes and devices, as for what a directory happens to have.</param>
  static FileStream OpenSource(string path, bool onlyRegular)
  {
    try
    {
      if (onlyRegular && !IsRegular(path))
        throw new FileException("It is a link, a pipe or a device. Name it in the command to upload what it leads to.");
      return new FileStream(path, new FileStreamOptions
      {
        Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0, Options = FileOptions.SequentialScan
      });
    }
    catch (Exception error) when (error is IOException and not FileException or UnauthorizedAccessException or Win32Exception) { throw new FileException(error.Message); }
  }

  // Downloads.

  internal async Task<int> DownloadAsync(CancellationToken token)
  {
    var source = BlobPath.Parse(words[0]);
    var target = words.Count == 2 ? words[1] : null;
    var skipExisting = Has("skip-existing");
    var version = option("version");
    if (source.IsFolder)
    {
      if (version != null)
        throw new ArgumentException("--version downloads one blob.");
      if (target is null or "-")
        throw new ArgumentException("Supply the directory to download the folder into.");
      if (File.Exists(target))
        throw new IOException($"{target} is a file.");
      var folder = await OpenAsync(source.Container, token);
      // Windows does not tell names apart by case, so one blob would silently replace the other.
      var taken = OperatingSystem.IsWindows() ? new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase) : null;
      string PathOf(string name) => taken?.TryAdd(name, 0) != false ? Path.Combine(target, FileNameOf(name))
          : throw new FileException("Another blob has the same name in other upper and lower case. Download it alone and name the file.");
      return await TransferAsync(folder.EnumerateAsync(source.Name, token), several: true, "Downloaded", static blob => blob.Name,
          (blob, cancel) => SaveAsync(folder, blob.Name, null, PathOf(blob.Name[source.Name.Length..]), skipExisting, cancel), quiet: false, token);
    }
    var container = await OpenAsync(source.Container, token);
    if (target == "-")
      return await TransferAsync(new[] { source.Name }.ToAsyncEnumerable(), several: false, "Downloaded", static name => name, async (name, cancel) =>
      {
        await using var download = await container.DownloadAsync(name, new() { VersionTag = version }, cancel);
        RequireKey(download.Properties);
        await using var output = OpenOutput();
        await download.Content.CopyToAsync(output, CopyBufferSize, cancel);
        return true;
      }, quiet: true, token);
    target ??= ".";
    var file = Directory.Exists(target) || Path.EndsInDirectorySeparator(target) ? Path.Combine(target, FileNameOf(source.Name[(source.Name.LastIndexOf('/') + 1)..])) : target;
    return await TransferAsync(new[] { source.Name }.ToAsyncEnumerable(), several: false, $"Saved {Printable(file)},", static name => name,
        (name, cancel) => SaveAsync(container, name, version, file, skipExisting, cancel), quiet: false, token);
  }

  /// <summary>Opens standard output so that a write fails once the reader of a pipe has gone, which the stream of the console ignores.</summary>
  static Stream OpenOutput()
  {
    var output = new FileStream(new SafeFileHandle(OperatingSystem.IsWindows() ? WindowsConsole.Output : 1, ownsHandle: false), FileAccess.Write, bufferSize: 0);
    // In a file, others that share it go on from where the console's stream leaves off.
    return output.CanSeek ? Console.OpenStandardOutput() : output;
  }

  /// <summary>The path below a directory for the name of a blob. A name that would lead out of the directory is refused.</summary>
  static string FileNameOf(string name) => name.Contains('\0') || name.Split('/').Any(static part => part is "" or "." or ".." ||
      OperatingSystem.IsWindows() && (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || LocalFiles.IsReservedOnWindows(part)))
      ? throw new FileException("Its name cannot be that of a file. Download it alone and name the file.") : name;

  /// <summary>Saves a blob to a file, which appears once it is complete. A pipe, a device or a link is written to as it is.</summary>
  async Task<bool> SaveAsync(IBlobContainer container, string name, string version, string path, bool skipExisting, CancellationToken token)
  {
    var exists = Path.Exists(path) || new FileInfo(path).LinkTarget != null;
    if (exists && skipExisting)
      return false;
    await using var download = await container.DownloadAsync(name, new() { VersionTag = version }, token);
    RequireKey(download.Properties);
    string pending = null;
    try
    {
      await using (var file = OpenTarget(path, exists, out pending))
        await download.Content.CopyToAsync(new MeteredStream(file, Meter), CopyBufferSize, token);
      if (pending != null)
        Local(() => { File.Move(pending, path, overwrite: true); return 0; });
      pending = null;
      return true;
    }
    finally
    {
      if (pending != null)
        File.Delete(pending);
    }
  }

  static FileStream OpenTarget(string path, bool exists, out string pending)
  {
    string temporary = null;
    var file = Local(() =>
    {
      if (Directory.Exists(path))
        throw new IOException($"{path} is a directory.");
      if (exists && !IsRegular(path))
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
      var directory = Path.GetDirectoryName(Path.GetFullPath(path));
      Directory.CreateDirectory(directory);
      temporary = Path.Combine(directory, $".ztblobd-{Guid.NewGuid():N}");
      return new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
    });
    pending = temporary;
    return file;
  }

  /// <summary>Works on a local file, whose errors concern that file only.</summary>
  static T Local<T>(Func<T> work)
  {
    try { return work(); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { throw new FileException(error.Message); }
  }
}
