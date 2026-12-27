using ZoneTree.AbstractFileStream;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// After SIGKILL the kernel can still hold a mapping of the shared WAL tail
/// briefly after releasing server.lock. On Windows, a virus scanner or indexer
/// can hold any file for a moment. Retry just that file open while the server
/// has exclusive ownership. Never reopen a partially recovered tree.
/// </summary>
internal sealed class MetadataFiles : IFileStreamProvider
{
  readonly LocalFileStreamProvider files = new();

  public IFileStream CreateFileStream(string path, FileMode mode, FileAccess access, FileShare share,
      int bufferSize = 4096, FileOptions options = FileOptions.None)
  {
    for (var delay = 1; ; delay *= 2)
    {
      try { return files.CreateFileStream(path, mode, access, share, bufferSize, options); }
      catch (IOException e) when (LocalFiles.IsHeld(e) && delay <= 128 &&
          (OperatingSystem.IsWindows() || share == FileShare.None && path.EndsWith(".wal.tail", StringComparison.Ordinal)))
      {
        Thread.Sleep(delay);
      }
    }
  }

  public bool FileExists(string path) => files.FileExists(path);
  public bool DirectoryExists(string path) => files.DirectoryExists(path);
  public void CreateDirectory(string path) => files.CreateDirectory(path);
  public void SyncDirectory(string path) => files.SyncDirectory(path);
  public void DeleteFile(string path) => files.DeleteFile(path);
  public void DeleteDirectory(string path, bool recursive) => files.DeleteDirectory(path, recursive);
  public string ReadAllText(string path) => files.ReadAllText(path);
  public byte[] ReadAllBytes(string path) => files.ReadAllBytes(path);
  public void Replace(string source, string destination, string backup) => files.Replace(source, destination, backup);
  public DurableFileWriter GetDurableFileWriter() => files.GetDurableFileWriter();
  public IDurableFileOperations GetDurableFileOperations() => files.GetDurableFileOperations();
  public IReadOnlyList<string> GetDirectories(string path) => files.GetDirectories(path);
  public IReadOnlyList<string> GetFiles(string path) => files.GetFiles(path);
  public void MoveFile(string source, string destination) => files.MoveFile(source, destination);
  public string CombinePaths(string first, string second) => files.CombinePaths(first, second);
}
