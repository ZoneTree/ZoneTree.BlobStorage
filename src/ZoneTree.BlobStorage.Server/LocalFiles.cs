using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ZoneTree.BlobStorage.Server;

/// <summary>What the storage needs of the file system beyond .NET, on each system it runs on.</summary>
internal static partial class LocalFiles
{
  const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

  internal static void CheckPlatform()
  {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
      throw new PlatformNotSupportedException("Blob storage requires Linux or Windows.");
  }

  /// <summary>
  /// Creates a directory that only this account can use. On Windows, Administrators and SYSTEM can as well, as root can on
  /// Linux.
  /// </summary>
  internal static void CreatePrivateDirectory(string path)
  {
    if (OperatingSystem.IsWindows())
      new DirectoryInfo(path).Create(PrivateTo<DirectorySecurity>(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
    else
      Directory.CreateDirectory(path, PrivateDirectory);
  }

  /// <summary>Whether only one account can use a directory. A copy made without its permissions is not private.</summary>
  internal static bool IsPrivateDirectory(string path)
      => OperatingSystem.IsWindows() ? IsPrivate(new DirectoryInfo(path).GetAccessControl()) : File.GetUnixFileMode(path) == PrivateDirectory;

  /// <summary>Opens a file for this process alone. If that creates it, only this account can use it.</summary>
  internal static FileStream OpenPrivateFile(string path, FileMode mode, FileAccess access)
  {
    if (!OperatingSystem.IsWindows())
      return new FileStream(path, new FileStreamOptions { Mode = mode, Access = access, Share = FileShare.None, BufferSize = 0, UnixCreateMode = PrivateFile });
    var rights = access == FileAccess.Write ? FileSystemRights.Write : FileSystemRights.Read | FileSystemRights.Write;
    // A buffer of one byte is none.
    return new FileInfo(path).Create(mode, rights, FileShare.None, 1, FileOptions.None, PrivateTo<FileSecurity>(InheritanceFlags.None));
  }

  /// <summary>Whether a file could not be opened because someone else has it open.</summary>
  internal static bool IsHeld(IOException error) => OperatingSystem.IsWindows()
      ? WindowsError(error) is 32 or 33 // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
      : error.HResult == 11; // EAGAIN, from flock

  /// <summary>
  /// Whether a disk lost what a file had. Any other failure, such as too many open files, says nothing about the contents.
  /// </summary>
  internal static bool IsDamage(IOException error) => OperatingSystem.IsWindows()
      // ERROR_CRC, SECTOR_NOT_FOUND, READ_FAULT, DATA_CHECKSUM_ERROR, IO_DEVICE, FILE_CORRUPT and DISK_CORRUPT
      ? WindowsError(error) is 23 or 27 or 30 or 323 or 1117 or 1392 or 1393
      : error.HResult is 5 or 74 or 117; // EIO, EBADMSG and EUCLEAN

  // The error of a Windows call, which .NET wraps as 0x8007xxxx.
  static int WindowsError(IOException error) => error.HResult >>> 16 == 0x8007 ? error.HResult & 0xFFFF : 0;

  /// <summary>
  /// Moves a complete directory to its name. On Windows the move is on the disk afterwards. On Linux the caller syncs the
  /// parent directory.
  /// </summary>
  internal static void MoveDirectory(string source, string destination)
  {
    if (!OperatingSystem.IsWindows())
    {
      Directory.Move(source, destination);
      return;
    }
    // A virus scanner that still reads one of the new files blocks the move for a moment.
    const int accessDenied = 5, sharingViolation = 32;
    const uint writeThrough = 8;
    for (var delay = 10; ; delay *= 2)
    {
      if (MoveFile(source, destination, writeThrough))
        return;
      var error = Marshal.GetLastPInvokeError();
      if (error is not (accessDenied or sharingViolation) || delay > 1280 || Path.Exists(destination))
        throw new IOException($"Could not rename '{source}' to '{destination}'. {new Win32Exception(error).Message}", unchecked((int)0x80070000 | error));
      Thread.Sleep(delay);
    }
  }

  [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool MoveFile(string source, string destination, uint flags);

  [SupportedOSPlatform("windows")]
  static T PrivateTo<T>(InheritanceFlags inheritance) where T : FileSystemSecurity, new()
  {
    var security = new T();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    using var identity = WindowsIdentity.GetCurrent();
    foreach (var account in (ReadOnlySpan<SecurityIdentifier>)[identity.User, new(WellKnownSidType.BuiltinAdministratorsSid, null), new(WellKnownSidType.LocalSystemSid, null)])
      security.AddAccessRule(new(account, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
    return security;
  }

  /// <summary>Whether permissions let in one account at most, besides Administrators and SYSTEM, and inherit nothing.</summary>
  [SupportedOSPlatform("windows")]
  internal static bool IsPrivate(FileSystemSecurity security)
  {
    if (!security.AreAccessRulesProtected)
      return false;
    ReadOnlySpan<WellKnownSidType> groups = [WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.BuiltinUsersSid,
        WellKnownSidType.BuiltinGuestsSid, WellKnownSidType.InteractiveSid, WellKnownSidType.NetworkSid, WellKnownSidType.AnonymousSid,
        WellKnownSidType.LocalSid, WellKnownSidType.ServiceSid, WellKnownSidType.BatchSid, WellKnownSidType.AccountDomainUsersSid];
    SecurityIdentifier only = null;
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
      var account = (SecurityIdentifier)rule.IdentityReference;
      if (rule.AccessControlType != AccessControlType.Allow || account.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
          account.IsWellKnown(WellKnownSidType.LocalSystemSid))
        continue;
      if (only != null && only != account)
        return false;
      foreach (var group in groups)
        if (account.IsWellKnown(group))
          return false;
      only = account;
    }
    return true;
  }

  /// <summary>Whether permissions let every user of the machine read a file.</summary>
  [SupportedOSPlatform("windows")]
  internal static bool IsOpenToUsers(FileSecurity security)
  {
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
      var account = (SecurityIdentifier)rule.IdentityReference;
      if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & FileSystemRights.ReadData) != 0 &&
          (account.IsWellKnown(WellKnownSidType.WorldSid) || account.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) ||
          account.IsWellKnown(WellKnownSidType.BuiltinUsersSid) || account.IsWellKnown(WellKnownSidType.InteractiveSid)))
        return true;
    }
    return false;
  }

  /// <summary>
  /// Whether Windows reads a name of a file or directory as something else: a device such as NUL, also with an extension,
  /// or the name without the dot or space at its end.
  /// </summary>
  internal static bool IsReservedOnWindows(string name)
  {
    var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
    return name.EndsWith('.') || name.EndsWith(' ') || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
        stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³';
  }
}
