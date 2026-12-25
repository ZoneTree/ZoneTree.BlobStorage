using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Pin the private files before transferring ownership. Never chown by pathname.</summary>
[SupportedOSPlatform("linux")]
sealed partial class SystemFiles : IDisposable
{
  const int EmptyPath = 0x1000; // AT_EMPTY_PATH
  [LibraryImport("libc", EntryPoint = "fchownat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial int ChangeOwner(SafeFileHandle fd, string path, uint owner, uint group, int flags);

  public sealed record Entry(string Path, ulong Mount, ulong Inode, uint Owner, uint Group, ushort Mode);
  readonly List<(SafeFileHandle Handle, Entry Before)> entries = [];
  public Entry[] Snapshot() => entries.Select(e => e.Before).ToArray();

  public static SystemFiles Open(DataRoot root)
  {
    var tree = new SystemFiles();
    try
    {
      using var parent = DataDirectory.OpenExisting(root.Root);
      var mount = DataDirectory.Status(parent).Mount;
      foreach (var path in root.PrivateFiles)
        tree.Add(parent, Path.GetFileName(path), path, mount);
      return tree;
    }
    catch
    {
      tree.Dispose();
      throw;
    }
  }

  void Add(SafeFileHandle parent, string name, string path, ulong mount)
  {
    using var pinned = DataDirectory.Open(Path.Combine(DataDirectory.PathOf(parent), name), metadataOnly: true);
    var info = DataDirectory.Status(pinned);
    if (info.Mount != mount || (info.Mode & 0xf000) != 0x8000 || info.Links != 1)
      throw new IOException($"Refusing to transfer a link, mount or special file at {path}.");
    var handle = File.OpenHandle(DataDirectory.PathOf(pinned), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    entries.Add((handle, new Entry(path, info.Mount, info.Inode, info.Owner, info.Group, info.Mode)));
  }

  public void Transfer(ServiceAccount account, Action verify)
  {
    var changed = new Stack<(SafeFileHandle Handle, Entry Before)>();
    try
    {
      foreach (var (handle, before) in entries)
      {
        File.SetUnixFileMode(handle, DataRoot.PrivateMode);
        changed.Push((handle, before));
        if (ChangeOwner(handle, "", account.UserId, account.GroupId, EmptyPath) != 0)
          throw new IOException($"Cannot transfer {before.Path}. {Marshal.GetLastPInvokeErrorMessage()}");
      }
      verify();
    }
    catch
    {
      var restored = true;
      foreach (var (handle, before) in changed)
      {
        restored &= ChangeOwner(handle, "", before.Owner, before.Group, EmptyPath) == 0;
        File.SetUnixFileMode(handle, (UnixFileMode)(before.Mode & 0x1ff));
      }
      if (!restored)
        throw new IOException("Could not restore file ownership. Check permissions before retrying.");
      throw;
    }
  }

  public void Dispose()
  {
    foreach (var (handle, _) in entries)
      handle.Dispose();
  }
}
