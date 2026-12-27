using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Local service paths and permissions. Keep the executable outside the service's writable tree.</summary>
[SupportedOSPlatform("windows")]
static class WindowsPaths
{
  static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
  static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
  static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

  public static string DirectoryPath(string value)
  {
    if (!Path.IsPathFullyQualified(value) || !char.IsAsciiLetter(value[0]) || value[1] != ':' ||
        value.Contains('%') || value[3..].Split('\\', '/').Any(part =>
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || LocalFiles.IsReservedOnWindows(part)))
      throw new ArgumentException("Use an absolute local directory without %, trailing spaces, trailing dots or parent references.");
    var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    if (path.Length <= 3)
      throw new ArgumentException("Choose a directory below the drive root.");
    return path;
  }

  public static void Validate(ServiceUnit unit)
  {
    if (unit.BinDir != DirectoryPath(unit.BinDir) || unit.Data != DirectoryPath(unit.Data) ||
        (unit.BinDir + "\\").StartsWith(unit.Data + "\\", StringComparison.OrdinalIgnoreCase) ||
        (unit.Data + "\\").StartsWith(unit.BinDir + "\\", StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("Use separate directories for the service executable and data.");
  }

  public static void Check(ServiceUnit unit)
  {
    Validate(unit);
    CheckPath(unit.BinDir, executable: true);
    CheckPath(unit.Data, executable: false);
    foreach (var path in new[] { unit.Root.Data, unit.Root.Metadata })
      if (new DirectoryInfo(path) is var storage && (storage.LinkTarget != null || storage.Exists && storage.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        throw new IOException($"Refusing to follow a link or junction at {path}.");
    CheckExecutable(new FileInfo(unit.Executable));
    CheckExecutable(new FileInfo(unit.InfoPath));
  }

  public static void CheckExecutable(FileInfo file)
  {
    if (file.LinkTarget != null || Directory.Exists(file.FullName) || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
      throw new IOException($"Expected a regular executable at {file.FullName}.");
    if (file.Exists)
      CheckAccess(file.GetAccessControl(), file.FullName, executable: true);
  }

  public static void CheckPath(string path, bool executable)
  {
    var dir = new DirectoryInfo(path);
    for (var current = dir; current != null; current = current.Parent)
    {
      if (current.LinkTarget != null || File.Exists(current.FullName) ||
          current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
        throw new IOException($"Refusing to follow a link, junction or file at {current.FullName}.");
      if (current.Exists)
        CheckAccess(current.GetAccessControl(), current.FullName, executable && current == dir);
    }
  }

  static bool Trusted(IdentityReference sid) => sid.Equals(Administrators) || sid.Equals(SystemAccount) || sid.Equals(TrustedInstaller);

  static void CheckAccess(FileSystemSecurity security, string path, bool executable)
  {
    var rights = FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
        FileSystemRights.DeleteSubdirectoriesAndFiles;
    if (executable)
      rights |= FileSystemRights.Write;
    var owner = security.GetOwner(typeof(SecurityIdentifier));
    if (!Trusted(owner))
      throw new IOException($"Choose an administrator-owned service path. {path} belongs to {owner}.");
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
      if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & rights) != 0 &&
          !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) && !Trusted(rule.IdentityReference))
        throw new IOException($"Protect {path} against replacement by other users.");
    }
  }

  static DirectorySecurity PrivateDirectory(SecurityIdentifier user)
  {
    var security = new DirectorySecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    void Allow(SecurityIdentifier sid, FileSystemRights rights, PropagationFlags propagation = PropagationFlags.None) =>
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            propagation, AccessControlType.Allow));
    Allow(Administrators, FileSystemRights.FullControl);
    Allow(SystemAccount, FileSystemRights.FullControl);
    // Allow modifying the contents, without permission to replace the protected directory itself.
    Allow(user, FileSystemRights.ReadAndExecute | FileSystemRights.Write);
    Allow(user, FileSystemRights.Modify, PropagationFlags.InheritOnly);
    return security;
  }

  static FileSecurity PrivateFile(SecurityIdentifier user)
  {
    var security = new FileSecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    foreach (var (account, rights) in new[] { (Administrators, FileSystemRights.FullControl), (SystemAccount, FileSystemRights.FullControl), (user, FileSystemRights.Modify) })
      security.AddAccessRule(new FileSystemAccessRule(account, rights, AccessControlType.Allow));
    return security;
  }

  /// <summary>Whether the service, Administrators and SYSTEM can use a file or directory, and nobody else.</summary>
  static bool HasPrivateAccess(FileSystemSecurity security, SecurityIdentifier service, bool isProtected = true)
  {
    if (isProtected && !security.AreAccessRulesProtected)
      return false;
    var ready = false;
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
      if (rule.AccessControlType != AccessControlType.Allow)
        return false;
      if (rule.IdentityReference.Equals(service))
        ready |= !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
            rule.FileSystemRights.HasFlag(FileSystemRights.Write | FileSystemRights.ReadAndExecute);
      else if (!Trusted(rule.IdentityReference))
        return false;
    }
    return ready;
  }

  /// <summary>
  /// Whether the service has private access to its data. Below the root, what has permissions of its own is checked: the
  /// metadata, and the configuration and lock files, which init protects for the account that runs it.
  /// </summary>
  public static bool HasPrivateAccess(ServiceUnit unit, SecurityIdentifier service) =>
      HasPrivateAccess(new DirectoryInfo(unit.Data).GetAccessControl(), service) &&
      (!unit.Root.IsInitialized || HasPrivateAccess(new DirectoryInfo(unit.Root.Metadata).GetAccessControl(), service)) &&
      unit.Root.PrivateFiles.All(path => !File.Exists(path) || HasPrivateAccess(new FileInfo(path).GetAccessControl(), service, isProtected: false));

  public static void PrepareData(ServiceUnit unit, SecurityIdentifier service, bool grant)
  {
    var dir = new DirectoryInfo(unit.Data);
    var security = PrivateDirectory(service);
    if (!dir.Exists)
    {
      // The parent can be shared by several services. Apply this account's ACL only to its own directory.
      dir.Parent.Create();
      Check(unit);
      dir.Create(security);
      Check(unit);
    }
    else if (grant)
    {
      // The operator has reviewed the change.
      CheckTree(dir);
      dir.SetAccessControl(security);
      GrantContents(unit, service);
    }
    if (!HasPrivateAccess(unit, service))
      throw new IOException("The service needs private access to its data directory.");
  }

  /// <summary>
  /// Gives the service what has permissions of its own in the data directory, such as the metadata, the configuration and
  /// local backups. Everything else inherits those of the directory.
  /// </summary>
  public static void GrantContents(ServiceUnit unit, SecurityIdentifier service) => CheckTree(new DirectoryInfo(unit.Data), item =>
  {
    if (item is DirectoryInfo directory)
    {
      if (directory.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected)
        directory.SetAccessControl(PrivateDirectory(service));
    }
    else if (item is FileInfo file && file.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected)
      file.SetAccessControl(PrivateFile(service));
  });

  /// <summary>Gives a password file to the account of a service.</summary>
  public static void GrantFile(string path, SecurityIdentifier service) => new FileInfo(path).SetAccessControl(PrivateFile(service));

  /// <summary>Visits what is in a directory, and refuses links and mounts.</summary>
  public static void CheckTree(DirectoryInfo directory, Action<FileSystemInfo> visit = null)
  {
    var pending = new Stack<DirectoryInfo>();
    pending.Push(directory);
    while (pending.TryPop(out var dir))
    {
      foreach (var item in dir.EnumerateFileSystemInfos())
      {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
          // Windows keeps a Unix socket as such a file. The server that made it left it here.
          if (item is FileInfo { LinkTarget: null, Length: 0 })
            continue;
          throw new IOException($"Refusing to change a tree containing a link, junction or mount at {item.FullName}.");
        }
        visit?.Invoke(item);
        if (item is DirectoryInfo sub)
          pending.Push(sub);
      }
    }
  }
}
