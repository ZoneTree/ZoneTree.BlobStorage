using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using ZoneTree.BlobStorage.Server.Tests;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

[Platform("Win")]
[SupportedOSPlatform("windows")]
public sealed class WindowsPasswordFileTests
{
  const string Password = "pässword with spaces #1 ";
  DirectoryInfo directory;
  string file;

  [SetUp]
  public void Create()
  {
    directory = Directory.CreateTempSubdirectory("password-");
    file = Path.Combine(directory.FullName, "secret");
  }

  [TearDown]
  public void Delete() => directory.Delete(true);

  [Test]
  public void WindowsEncryptsForThisAccount()
  {
    PasswordFile.WriteForWindows(file, Password, replace: false);
    var text = File.ReadAllText(file);
    Assert.That(text, Does.StartWith("ztblobd-password-windows:").And.Not.Contain("spaces"));
    Assert.That(LocalFiles.IsPrivate(new FileInfo(file).GetAccessControl()), Is.True);
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
    Assert.That(() => PasswordFile.WriteForWindows(file, "other", replace: false), Throws.InstanceOf<IOException>());
    PasswordFile.WriteForWindows(file, "other", replace: true);
    Assert.That(PasswordFile.Read(file), Is.EqualTo("other"));
    Assert.That(directory.GetFiles(), Has.Length.EqualTo(1));

    foreach (var damaged in new[] { text[..^6], text[..60] + (text[60] == 'A' ? 'B' : 'A') + text[61..], "ztblobd-password-windows:", "ztblobd-password-windows:?" })
    {
      TestFiles.WritePrivate(file, damaged);
      Assert.That(() => PasswordFile.Read(file), Throws.ArgumentException.With.Message.Contains("--replace"), damaged);
    }
  }

  [Test]
  public void APlainFileMustBeClosedToOthers()
  {
    TestFiles.WritePrivate(file, Password + "\r\n");
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
    var security = new FileInfo(file).GetAccessControl();
    security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
    new FileInfo(file).SetAccessControl(security);
    Assert.That(() => PasswordFile.Read(file), Throws.ArgumentException.With.Message.Contains("icacls"));
  }

  [Test]
  public void AFileForAServiceIsReadableByItsAccountAndAdministrators()
  {
    if (!Environment.IsPrivilegedProcess)
      Assert.Ignore("Needs an administrator.");
    var service = WindowsAccount.Sid(WindowsAccount.Name(@"NT AUTHORITY\LocalService"));
    PasswordFile.WriteForWindows(file, Password, replace: false, service);
    var readers = new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
        .Cast<FileSystemAccessRule>().Select(rule => rule.IdentityReference);
    Assert.That(readers, Is.EquivalentTo(new[]
    {
      service, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)
    }));
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
  }

  [Test]
  public async Task TheCommandStoresAPasswordAndReplacesOnRequest()
  {
    if (!Console.IsInputRedirected)
      Assert.Ignore("The password would come from the terminal.");
    Task<int> Run(string input, params string[] args)
    {
      Console.SetIn(new StringReader(input));
      return Cli.RunAsync(["protect-password", .. args], _ => null, default);
    }
    var before = Console.In;
    try
    {
      Assert.That(await Run("first\n", file), Is.Zero);
      Assert.That(await Run("second\n", file), Is.EqualTo(1));
      Assert.That(PasswordFile.Read(file), Is.EqualTo("first"));
      Assert.That(await Run("second\n", "--replace", file), Is.Zero);
      Assert.That(PasswordFile.Read(file), Is.EqualTo("second"));
      Assert.That(await Run("third\n", file, "--replace", "--for", "not-installed"), Is.EqualTo(1));
      Assert.That(PasswordFile.Read(file), Is.EqualTo("second"));
    }
    finally { Console.SetIn(before); }
  }
}
