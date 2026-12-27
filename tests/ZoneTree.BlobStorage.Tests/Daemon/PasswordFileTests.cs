namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

[Platform("Linux")]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class PasswordFileTests
{
  const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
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

  /// <summary>A machine with an ID and without systemd-creds.</summary>
  PasswordKeys Machine(string id)
  {
    var path = Path.Combine(directory.FullName, "machine-" + Guid.NewGuid().ToString("N"));
    File.WriteAllText(path, id);
    return new(path, "/none");
  }

  string Script(string text)
  {
    var path = Path.Combine(directory.FullName, "script-" + Guid.NewGuid().ToString("N"));
    File.WriteAllText(path, "#!/bin/sh\n" + text);
    File.SetUnixFileMode(path, Private | UnixFileMode.UserExecute);
    return path;
  }

  void WritePlain(string text, UnixFileMode mode = Private)
  {
    File.WriteAllText(file, text);
    File.SetUnixFileMode(file, mode);
  }

  [Test]
  public void AnEncryptedFileWorksOnItsMachineOnly()
  {
    var first = Machine("0123456789abcdef0123456789abcdef\n");
    Assert.That(PasswordFile.Write(file, Password, replace: false, keys: first), Does.Contain("no systemd-creds"));
    Assert.That(File.GetUnixFileMode(file), Is.EqualTo(Private));
    Assert.That(File.ReadAllText(file), Does.Not.Contain("pässword"));
    Assert.That(Directory.GetFiles(directory.FullName), Is.EquivalentTo(new[] { file, first.IdFile }));
    var before = File.ReadAllText(file);
    Assert.That(PasswordFile.Read(file, first), Is.EqualTo(Password));
    Assert.That(() => PasswordFile.Read(file, Machine("1123456789abcdef0123456789abcdef\n")),
        Throws.ArgumentException.With.Message.Contains("another machine").And.Message.Contains("--replace"));
    // The same password gives another text each time.
    PasswordFile.Write(file, Password, replace: true, keys: first);
    Assert.That(File.ReadAllText(file), Is.Not.EqualTo(before));
  }

  [Test]
  public void SystemdEncryptsWhereItCan()
  {
    if (PasswordFile.Write(file, Password, replace: false) is { } problem)
      Assert.Ignore(problem);
    var text = File.ReadAllText(file);
    Assert.That(text, Does.StartWith("ztblobd-password-systemd:"));
    Assert.That(File.GetUnixFileMode(file), Is.EqualTo(Private));
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
    // The file says what it needs. The ID of the machine is no way around it.
    Assert.That(() => PasswordFile.Read(file, new(Credentials: "/none")), Throws.ArgumentException.With.Message.Contains("no systemd-creds"));
    WritePlain(text[..40] + (text[40] == 'A' ? 'B' : 'A') + text[41..]);
    Assert.That(() => PasswordFile.Read(file), Throws.ArgumentException.With.Message.Contains("--replace"));
  }

  [TestCase("echo too old >&2; exit 1", "too old")]
  [TestCase("cat", null)]
  [TestCase("cat >/dev/null; echo other", "another password")]
  public void ASystemdThatFailsIsNotUsed(string script, string problem)
  {
    var keys = new PasswordKeys(Credentials: Script(script));
    var said = PasswordFile.Write(file, Password, replace: false, keys: keys);
    // The one that only copies has its output rejected too, as it lost the spaces.
    Assert.That(said, problem == null ? Is.Not.Null : Does.Contain(problem));
    Assert.That(File.ReadAllText(file), Does.StartWith("ztblobd-password-machine:"));
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
  }

  [Test]
  public void ADamagedFileIsRefused()
  {
    PasswordFile.Write(file, Password, replace: false, keys: new(Credentials: "/none"));
    var text = File.ReadAllText(file).TrimEnd();
    var start = text.IndexOf(':') + 1;
    foreach (var damaged in new[] { text[..start], text[..^4], text[..(start + 8)], text + "!", text[..start] + (text[start] == 'A' ? 'B' : 'A') + text[(start + 1)..] })
    {
      WritePlain(damaged);
      Assert.That(() => PasswordFile.Read(file), Throws.ArgumentException.With.Message.Contains("damaged"), damaged);
    }
  }

  [Test]
  public void AMachineWithoutAnIdNeedsAPlainFile()
  {
    foreach (var id in new[] { Machine(""), Machine("uninitialized\n"), Machine(new string('0', 32)), new PasswordKeys("/none", "/none") })
      Assert.That(() => PasswordFile.Write(file, Password, replace: false, keys: id), Throws.InvalidOperationException.With.Message.Contains("0600"));
    Assert.That(File.Exists(file), Is.False);
  }

  [Test]
  public void APlainFileMustBeClosedToOthers()
  {
    WritePlain(Password + "\r\n");
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
    WritePlain(Password, Private | UnixFileMode.GroupRead);
    Assert.That(PasswordFile.Read(file), Is.EqualTo(Password));
    WritePlain(Password, Private | UnixFileMode.OtherRead);
    Assert.That(() => PasswordFile.Read(file), Throws.ArgumentException.With.Message.Contains("chmod 600"));
    foreach (var invalid in new[] { "", "\n", "two\nlines" })
    {
      WritePlain(invalid);
      Assert.That(() => PasswordFile.Read(file), Throws.ArgumentException.With.Message.Contains("single line"));
    }
  }

  [Test]
  public void AClosedDirectoryOffersSudoBeforeAskingForThePassword()
  {
    if (Environment.IsPrivilegedProcess)
      Assert.Ignore("Nothing is closed to root.");
    var closed = directory.CreateSubdirectory("closed").FullName;
    var target = Path.Combine(closed, "secret");
    var output = new StringWriter();
    var answers = new Queue<string>();
    string[] elevated = null;
    CliTerminal Terminal(bool interactive) => new(output, output, answers.Dequeue, _ => throw new AssertionException("It asked for the password."), interactive, false)
    {
      Sudo = args => { elevated = args; return 7; }
    };
    foreach (var mode in new[] { UnixFileMode.UserRead | UnixFileMode.UserExecute, UnixFileMode.None })
    {
      File.SetUnixFileMode(closed, mode);
      elevated = null;
      answers.Enqueue("y");
      Assert.That(Cli.ProtectPassword([target, "--replace"], Terminal(true)), Is.EqualTo(7));
      Assert.That(elevated, Is.EqualTo(new[] { "protect-password", target, "--replace" }));
      elevated = null;
      answers.Enqueue("n");
      Assert.That(Cli.ProtectPassword([target], Terminal(true)), Is.EqualTo(1));
      // A script cannot answer, and gets the command instead.
      output.GetStringBuilder().Clear();
      Assert.That(Cli.ProtectPassword([target], Terminal(false)), Is.EqualTo(1));
      Assert.That(elevated, Is.Null);
      Assert.That(output.ToString(), Does.Contain($"belongs to {Environment.UserName}").And.Contain("sudo").And.Contain($"protect-password {target}"));
    }
    File.SetUnixFileMode(closed, Private | UnixFileMode.UserExecute);
    Assert.That(Directory.GetFileSystemEntries(closed), Is.Empty);
  }

  /// <summary>An installed service that runs as a given account, in a directory of the test.</summary>
  sealed class Host(string directory, ServiceInstance instance, string uid, string gid) : LinuxHost(instance)
  {
    public override string UnitPath => Path.Combine(directory, Instance.UnitName);
    protected override (int Code, string Output, string Error) Execute(string tool, string[] args, string input = null, bool stream = false) => tool switch
    {
      "id" => (0, "1000", ""),
      "getent" => uid == null ? (2, "", "") : (0, $"{args[1]}:x:{uid}:{gid}:service:/:/usr/sbin/nologin", ""),
      _ => throw new AssertionException($"It ran {tool}.")
    };
  }

  [Test]
  public void AFileForAServiceIsMadeForItsAccount()
  {
    if (Environment.IsPrivilegedProcess || !Console.IsInputRedirected)
      Assert.Ignore("Needs an ordinary account and no terminal.");
    var data = directory.CreateSubdirectory("data").FullName;
    var target = Path.Combine(data, "secret");
    var output = new StringWriter();
    string[] elevated = null;
    string uid = "123", gid = "123";
    int Run(string input, bool interactive, params string[] args)
    {
      output.GetStringBuilder().Clear();
      elevated = null;
      Console.SetIn(new StringReader(input));
      return Cli.ProtectPassword(args, new(output, output, () => "y", _ => "", interactive, false) { Sudo = all => { elevated = all; return 7; } },
          instance => new Host(directory.FullName, instance, uid, gid));
    }
    void Install(string name, string user) =>
        File.WriteAllText(Path.Combine(directory.FullName, $"ztblobd-{name}.service"), new ServiceUnit(new(name), "/opt/ztblobd", data, user).Render());
    var before = Console.In;
    try
    {
      // This account can write to the folder, and still needs root to make a file for another account.
      Install("media", "somebody-else");
      Assert.That(Run("first\n", true, "--for", "media", target), Is.EqualTo(7));
      Assert.That(elevated, Is.EqualTo(new[] { "protect-password", "--for", "media", target }));
      Assert.That(Run("first\n", false, target, "--for=media"), Is.EqualTo(1));
      Assert.That(output.ToString(), Does.Contain("somebody-else").And.Contain("sudo").And.Contain("--for=media"));

      // Nothing asks for root or a password if the service could not use the file.
      Assert.That(Run("first\n", true, "--for", "media", "/home/secret"), Is.EqualTo(1));
      Assert.That(output.ToString(), Does.Contain("outside /home"));
      foreach (var name in new[] { "other", "../media", "" })
      {
        Assert.That(Run("first\n", true, target, "--for=" + name), Is.EqualTo(1));
        Assert.That(output.ToString(), Does.Contain("not installed"));
      }
      uid = null;
      Assert.That(Run("first\n", true, "--for", "media", target), Is.EqualTo(1));
      Assert.That(output.ToString(), Does.Contain("does not exist"));
      File.AppendAllText(Path.Combine(directory.FullName, "ztblobd-media.service"), "# edited\n");
      Assert.That(Run("first\n", true, "--for", "media", target), Is.EqualTo(1));
      Assert.That(output.ToString(), Does.Contain("edited unit"));
      Assert.That(Run("first\n", true, target, "--for"), Is.EqualTo(2));
      Assert.That(Run("first\n", true, "--for", "--replace", target), Is.EqualTo(2));
      Assert.That(elevated, Is.Null);
      Assert.That(File.Exists(target), Is.False);

      // A service of this account needs no root.
      using (var own = File.OpenHandle(Script("")))
        (uid, gid) = (DataDirectory.Status(own).Owner.ToString(), DataDirectory.Status(own).Group.ToString());
      Install("mine", Environment.UserName);
      Assert.That(Run("first\n", false, "--for", "mine", target), Is.Zero, output.ToString());
      Assert.That(PasswordFile.Read(target), Is.EqualTo("first"));
      Assert.That(File.GetUnixFileMode(target), Is.EqualTo(Private));

      // An account that cannot be given the file leaves nothing behind.
      Assert.That(() => PasswordFile.Write(file, Password, replace: false, new(123, 123)), Throws.InstanceOf<IOException>());
      Assert.That(Directory.GetFiles(directory.FullName, "secret*"), Is.Empty);
    }
    finally { Console.SetIn(before); }
  }

  [Test]
  public async Task TheCommandStoresAPasswordAndReplacesOnRequest()
  {
    Task<int> Run(string input, params string[] args)
    {
      Console.SetIn(new StringReader(input));
      return Cli.RunAsync(["protect-password", .. args], _ => null, default);
    }
    if (!Console.IsInputRedirected)
      Assert.Ignore("The password would come from the terminal.");
    var before = Console.In;
    try
    {
      Assert.That(await Run("first\n", file), Is.Zero);
      Assert.That(PasswordFile.Read(file), Is.EqualTo("first"));
      Assert.That(await Run("second\n", file), Is.EqualTo(1));
      Assert.That(PasswordFile.Read(file), Is.EqualTo("first"));
      Assert.That(await Run("second\n", "--replace", file), Is.Zero);
      Assert.That(PasswordFile.Read(file), Is.EqualTo("second"));
      Assert.That(await Run("\n", file, "--replace"), Is.EqualTo(2));
      Assert.That(await Run("third\n"), Is.EqualTo(2));
      Assert.That(await Run("third\n", file, "other"), Is.EqualTo(2));
      Assert.That(await Run("third\n", file, "--unknown"), Is.EqualTo(2));
      Assert.That(PasswordFile.Read(file), Is.EqualTo("second"));
    }
    finally { Console.SetIn(before); }
  }
}
