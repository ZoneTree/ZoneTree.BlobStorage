using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using ZoneTree.AbstractFileStream;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Backups in a directory of this machine, each object a file. Only its owner can read them.</summary>
[SupportedOSPlatform("linux")]
internal sealed class DirectoryTarget : IBackupTarget
{
  const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
  const string PendingPrefix = ".pending-";
  const string LockFile = ".lock";
  const int WouldBlock = 11;
  const int BufferSize = 1024 * 1024;

  readonly string root;
  readonly LocalFileStreamProvider files = new();
  readonly ConcurrentDictionary<string, byte> changed = new(StringComparer.Ordinal);
  FileStream reservation;

  internal DirectoryTarget(string root) => this.root = root;

  string PathOf(string name) => Path.Combine(root, name);

  public Task<bool> IsEmptyAsync(CancellationToken token)
      // The root of a file system of its own has a lost+found.
      => Task.FromResult(!Directory.Exists(root) || !Directory.EnumerateFileSystemEntries(root).Any(static path => !IsIgnored(Path.GetFileName(path))));

  static bool IsIgnored(string name) => name is "lost+found" or LockFile || name.StartsWith(PendingPrefix, StringComparison.Ordinal);

  public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken token)
  {
    await Task.CompletedTask.ConfigureAwait(false);
    var directory = new DirectoryInfo(PathOf(prefix));
    if (!directory.Exists)
      yield break;
    foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
    {
      token.ThrowIfCancellationRequested();
      yield return new(Path.GetRelativePath(root, file.FullName), file.Length, file.LastWriteTimeUtc);
    }
  }

  public Task<Stream> OpenAsync(string name, CancellationToken token)
  {
    try
    {
      return Task.FromResult<Stream>(new FileStream(PathOf(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
          BufferSize, FileOptions.SequentialScan));
    }
    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
    {
      return Task.FromResult<Stream>(null);
    }
  }

  public async Task WriteAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token)
      => await WriteAsync(name, (file, stop) => file.WriteAsync(content, stop).AsTask(), overwrite: true, token).ConfigureAwait(false);

  public async Task WriteAsync(string name, Stream content, CancellationToken token)
      => await WriteAsync(name, (file, stop) => content.CopyToAsync(file, BufferSize, stop), overwrite: true, token).ConfigureAwait(false);

  public Task<bool> TryCreateAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token)
      => WriteAsync(name, (file, stop) => file.WriteAsync(content, stop).AsTask(), overwrite: false, token);

  // The name appears once the bytes are on the disk.
  async Task<bool> WriteAsync(string name, Func<FileStream, CancellationToken, Task> write, bool overwrite, CancellationToken token)
  {
    var path = PathOf(name);
    var directory = Path.GetDirectoryName(path);
    CreateDirectory(directory);
    var pending = Path.Combine(root, PendingPrefix + Guid.NewGuid().ToString("N"));
    try
    {
      var file = new FileStream(pending, new FileStreamOptions
      {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        BufferSize = 0,
        UnixCreateMode = PrivateFile
      });
      await using (file.ConfigureAwait(false))
      {
        await write(file, token).ConfigureAwait(false);
        file.Flush(flushToDisk: true);
      }
      if (!overwrite && File.Exists(path))
        return false;
      File.Move(pending, path, overwrite);
      changed[directory] = 0;
      return true;
    }
    finally
    {
      File.Delete(pending);
    }
  }

  void CreateDirectory(string directory)
  {
    if (Directory.Exists(directory))
      return;
    var parent = Path.GetDirectoryName(directory);
    if (parent != null)
      CreateDirectory(parent);
    Directory.CreateDirectory(directory, PrivateDirectory);
    if (parent != null)
      changed[parent] = 0;
  }

  public Task DeleteAsync(IReadOnlyCollection<string> names, CancellationToken token)
  {
    foreach (var name in names)
    {
      token.ThrowIfCancellationRequested();
      var path = PathOf(name);
      try { File.Delete(path); }
      catch (DirectoryNotFoundException) { continue; }
      // The directory of a volume goes with its last piece.
      if (name.StartsWith(BackupNames.Volumes, StringComparison.Ordinal))
        for (var directory = Path.GetDirectoryName(path);
            directory.Length > PathOf(BackupNames.Volumes).Length && !Directory.EnumerateFileSystemEntries(directory).Any();
            directory = Path.GetDirectoryName(directory))
          Directory.Delete(directory);
    }
    return Task.CompletedTask;
  }

  // A disk fails the read of a block that it lost, and some file systems that of one with a wrong checksum: EIO, EBADMSG
  // and EUCLEAN. Any other failure, such as too many open files, says nothing about the contents.
  public bool IsDamage(Exception error) => error is IOException { HResult: 5 or 74 or 117 };

  public Task SyncAsync(CancellationToken token)
  {
    foreach (var directory in changed.Keys)
    {
      token.ThrowIfCancellationRequested();
      changed.TryRemove(directory, out _);
      if (Directory.Exists(directory))
        files.SyncDirectory(directory);
    }
    return Task.CompletedTask;
  }

  public Task DeleteUnfinishedAsync()
  {
    foreach (var path in Directory.EnumerateFiles(root, PendingPrefix + "*"))
      File.Delete(path);
    // A backup that was cut off may not have synced the names of the files it completed, which the next one counts on.
    foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Append(root))
      changed[directory] = 0;
    return Task.CompletedTask;
  }

  public void Reserve()
  {
    CreateDirectory(root);
    try
    {
      reservation = new FileStream(PathOf(LockFile), new FileStreamOptions
      {
        Mode = FileMode.OpenOrCreate,
        Access = FileAccess.ReadWrite,
        Share = FileShare.None,
        BufferSize = 0,
        UnixCreateMode = PrivateFile
      });
    }
    catch (IOException error) when (error.HResult == WouldBlock)
    {
      throw new IOException($"Another process is writing backups to {root}. Try again once it is done.", error);
    }
  }

  public ValueTask DisposeAsync() => reservation?.DisposeAsync() ?? ValueTask.CompletedTask;
}
