using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class LocalFilesTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("files-");

  [TearDown]
  public void Delete() => root.Delete(true);

  string At(string name) => Path.Combine(root.FullName, name);

  [Test]
  public void APrivateDirectoryIsToldFromOthers()
  {
    LocalFiles.CreatePrivateDirectory(At("private"));
    Assert.That(LocalFiles.IsPrivateDirectory(At("private")), Is.True);
    File.WriteAllText(At("private/file"), "text");
    Assert.That(File.ReadAllText(At("private/file")), Is.EqualTo("text"));
    Directory.CreateDirectory(At("other"));
    if (OperatingSystem.IsWindows())
      Allow(new DirectoryInfo(At("private")), WellKnownSidType.BuiltinUsersSid);
    else
      File.SetUnixFileMode(At("other"), (UnixFileMode)0b111_101_101);
    Assert.That(LocalFiles.IsPrivateDirectory(At("other")), Is.False);
    if (OperatingSystem.IsWindows())
      Assert.That(LocalFiles.IsPrivateDirectory(At("private")), Is.False, "Users got access.");
  }

  [SupportedOSPlatform("windows")]
  static void Allow(DirectoryInfo directory, WellKnownSidType account)
  {
    var security = directory.GetAccessControl();
    security.AddAccessRule(new(new SecurityIdentifier(account, null), FileSystemRights.Read, AccessControlType.Allow));
    directory.SetAccessControl(security);
  }

  [Test]
  public void APrivateFileIsOpenOnce()
  {
    using var first = LocalFiles.OpenPrivateFile(At("file"), FileMode.CreateNew, FileAccess.ReadWrite);
    first.Write("text"u8);
    first.Position = 0;
    Assert.That(first.ReadByte(), Is.EqualTo('t'));
    var held = Assert.Throws<IOException>(() => LocalFiles.OpenPrivateFile(At("file"), FileMode.OpenOrCreate, FileAccess.ReadWrite));
    Assert.That((LocalFiles.IsHeld(held), LocalFiles.IsDamage(held)), Is.EqualTo((true, false)));
    var there = Assert.Throws<IOException>(() => LocalFiles.OpenPrivateFile(At("file"), FileMode.CreateNew, FileAccess.Write));
    Assert.That(LocalFiles.IsHeld(there), Is.False);
    if (OperatingSystem.IsWindows())
    {
      var security = new FileInfo(At("file")).GetAccessControl();
      Assert.That((LocalFiles.IsPrivate(security), LocalFiles.IsOpenToUsers(security)), Is.EqualTo((true, false)));
    }
    else
      Assert.That(File.GetUnixFileMode(At("file")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
  }

  [Test]
  public void ADirectoryMovesOnlyToAFreeName()
  {
    Directory.CreateDirectory(At("source/inner"));
    File.WriteAllText(At("source/inner/file"), "text");
    LocalFiles.MoveDirectory(At("source"), At("target"));
    Assert.That(File.ReadAllText(At("target/inner/file")), Is.EqualTo("text"));
    Assert.That(Directory.Exists(At("source")), Is.False);
    Directory.CreateDirectory(At("source"));
    Assert.Throws<IOException>(() => LocalFiles.MoveDirectory(At("source"), At("target")));
    Assert.That(File.Exists(At("target/inner/file")), Is.True);
  }

  [TestCase("nul", true)]
  [TestCase("COM1.txt", true)]
  [TestCase("Lpt0", true)]
  [TestCase("aux .log", true)]
  [TestCase("end.", true)]
  [TestCase("end ", true)]
  [TestCase("console", false)]
  [TestCase("com10", false)]
  [TestCase("com", false)]
  [TestCase(".nul", false)]
  [TestCase("before-upgrade", false)]
  public void NamesThatWindowsReadsAsOthersAreKnown(string name, bool reserved)
  {
    Assert.That(LocalFiles.IsReservedOnWindows(name), Is.EqualTo(reserved));
    if (reserved && OperatingSystem.IsWindows())
      Assert.Throws<ArgumentException>(() => BackupNames.ValidateNew(name));
    else if (name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
      BackupNames.ValidateNew(name);
  }
}
