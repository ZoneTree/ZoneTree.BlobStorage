using System.Text;
using ZoneTree.BlobStorage.Server.Daemon;

namespace ZoneTree.BlobStorage.Server.Tests;

/// <summary>Files for tests, on each system the server runs on.</summary>
internal static class TestFiles
{
  /// <summary>Writes a file that only this account can use, as a password or a key needs.</summary>
  internal static string WritePrivate(string path, string text)
  {
    using var file = LocalFiles.OpenPrivateFile(path, FileMode.Create, FileAccess.Write);
    file.Write(Encoding.UTF8.GetBytes(text));
    return path;
  }

  internal static void WriteEncryptedPassword(string path, string password)
  {
    if (OperatingSystem.IsWindows())
      PasswordFile.WriteForWindows(path, password, replace: false);
    else if (OperatingSystem.IsLinux())
      PasswordFile.Write(path, password, replace: false);
  }

  /// <summary>Links to a file or directory. Windows only lets administrators and developers do that.</summary>
  internal static void Link(string path, string target)
  {
    try
    {
      if (Directory.Exists(target))
        Directory.CreateSymbolicLink(path, target);
      else
        File.CreateSymbolicLink(path, target);
    }
    catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xFFFF) == 1314) // ERROR_PRIVILEGE_NOT_HELD
    {
      Assert.Ignore("This account may not create links.");
    }
  }
}
