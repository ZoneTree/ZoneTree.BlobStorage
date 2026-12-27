namespace ZoneTree.BlobStorage.Server.Daemon;

sealed record ServiceAccount(uint UserId, uint GroupId);

/// <summary>Identify the directory and permissions the operator reviewed, even if its path is replaced.</summary>
sealed record DirectoryPermissions(string Device, string Inode, uint OwnerId, uint GroupId,
    string Owner, string Group, UnixFileMode Mode)
{
  const UnixFileMode GroupAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;
  public UnixFileMode WithGroupAccess => Mode | GroupAccess;

  // A non-root preview cannot run as the service account. A new account has its own new group.
  public bool Allows(ServiceAccount account)
  {
    var required = account?.UserId == OwnerId ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute :
        account?.GroupId == GroupId ? GroupAccess : UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
    return (Mode & required) == required;
  }
}

sealed record DataAccessChange(DirectoryPermissions Before, ServiceAccount Account, string Group)
{
  internal static string Octal(UnixFileMode mode) => Convert.ToString((int)mode, 8).PadLeft(3, '0');
  internal static string Change(string from, string to) => from == to ? $"{from} (unchanged)" : $"{from} → {to}";

  public void Review(CliTerminal ui)
  {
    ui.Row("Owner", $"{Before.Owner} (unchanged)");
    ui.Row("Group", Change(Before.Group, Group));
    ui.Row("Permissions", Change(Octal(Before.Mode), Octal(Before.WithGroupAccess)));
  }
}

/// <summary>A private file as the operator reviewed it.</summary>
sealed record SystemFile(string Path, ulong Mount, ulong Inode, uint Owner, uint Group, ushort Mode);

sealed record SystemAccessChange(ServiceAccount Account, string Group, SystemFile[] Entries)
{
  public void Review(ServiceUnit unit, CliTerminal ui)
  {
    ui.Row("Owner", unit.User);
    ui.Row("Group", Group);
    ui.Row("Permissions", "0600");
    foreach (var file in Entries)
      ui.Row("File", file.Path);
  }
}
