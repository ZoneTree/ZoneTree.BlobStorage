using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

[Platform("Win")]
[SupportedOSPlatform("windows")]
public sealed class WindowsServiceTests
{
  static readonly ServiceInstance Instance = new("integration");

  [TestCase(@"C:\")]
  [TestCase(@"\\server\share\data")]
  [TestCase(@"C:\data\..\Windows")]
  [TestCase(@"C:\data\trailing.")]
  [TestCase(@"C:\data:alt")]
  [TestCase("C:\\data\\\" --other")]
  [TestCase(@"C:\CON\server")]
  [TestCase(@"C:\%variable%")]
  [TestCase(@"relative\data")]
  public void UnsafeServicePathsAreRejected(string path) =>
      Assert.Throws<ArgumentException>(() => WindowsPaths.DirectoryPath(path));

  [Test]
  public void ServiceCommandLineQuotesPathsAndKeepsCodeOutsideData()
  {
    var unit = new ServiceUnit(Instance, @"C:\Program Files\ZoneTree.BlobStorage", @"D:\Data Files", Instance.WindowsAccount);
    WindowsPaths.Validate(unit);
    Assert.That(WindowsHost.CommandLine(unit), Is.EqualTo(
        "\"C:\\Program Files\\ZoneTree.BlobStorage\\ztblobd.exe\" --windows-service --name integration --data \"D:\\Data Files\""));
    Assert.Throws<ArgumentException>(() => WindowsPaths.Validate(unit with { BinDir = @"D:\data files\bin" }));
    Assert.Throws<ArgumentException>(() => WindowsPaths.Validate(unit with { Data = unit.BinDir }));
    Assert.That(Cli.Quote(@"D:\Ada's data"), Is.EqualTo(@"'D:\Ada''s data'"));
  }

  [TestCase("2026-01-02T03:04:05.678Z error the disk is full", EventLogEntryType.Error)]
  [TestCase("2026-01-02T03:04:05.678Z warn  a blob is damaged", EventLogEntryType.Warning)]
  [TestCase("2026-01-02T03:04:05.678Z info  no error here", EventLogEntryType.Information)]
  [TestCase("ztblobd run: The port is in use.", EventLogEntryType.Error)]
  [TestCase("ztblobd listening on 127.0.0.1:7800", EventLogEntryType.Information)]
  public void TheEventLogShowsTheLevelOfALine(string line, EventLogEntryType level) => Assert.That(WindowsLog.Level(line), Is.EqualTo(level));

  [Test]
  public void PreviewAndValidationDoNotChangeTheMachine()
  {
    var output = new StringWriter();
    var ui = new CliTerminal(output, output, null, null, false, false);
    var host = new PreviewHost();
    var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    int Preview(params string[] args) =>
        ServiceCommand.Run("install", ["--name", Instance.Name, "--dry-run", "--data", Path.Combine(root, "data"),
            "--bin-dir", Path.Combine(root, "bin"), .. args], _ => null, host, ui);
    Assert.That(Preview("--admin-password-file", "does-not-exist"), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain(Instance.WindowsAccount).And.Contain(InstanceCatalog.Suggest(host))
        .And.Contain("ztblobd.exe").And.Not.Contain("systemd").And.Not.Contain("sudo"));
    Assert.That(Preview("--listen", "0.0.0.0:9000"), Is.EqualTo(2));
    Assert.That(Preview("--service-user", @".\blobsvc", "--service-password-file", "does-not-exist"), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain(@".\blobsvc"));
    Assert.That(Preview("--take-system-ownership"), Is.EqualTo(2));
    Assert.That(Preview("--unix-peer-logins"), Is.EqualTo(2));
    Assert.That(ServiceCommand.Run("install", ["--name", Instance.Name, "--non-interactive"], _ => null, host, ui), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("PowerShell as Administrator"));
    Assert.That(Directory.Exists(root), Is.False);
    Assert.That(Systemd.ListenSockets(_ => throw new AssertionException("unexpected systemd lookup")), Is.Empty);
  }

  [Test]
  public async Task HelpNamesNoLinuxFeature()
  {
    var before = Console.Out;
    foreach (var command in new[] { "", "run", "init", "restore", "backup", "blob", "container", "protect-password", "install", "upgrade", "uninstall", "start",
        "status", "logs", "enable", "disable", "autostart", "instances", "user", "drain" })
    {
      using var output = new StringWriter();
      Console.SetOut(output);
      try { Assert.That(await Cli.RunAsync(command == "" ? ["--help"] : [command, "--help"], _ => null, default), Is.Zero, command); }
      finally { Console.SetOut(before); }
      Assert.That(output.ToString(), Does.Not.Contain("systemd").And.Not.Contain("sudo").And.Not.Contain("root-owned").And.Not.Contain("chmod")
          .And.Not.Contain("--user-service").And.Not.Contain("/run/").And.Not.Contain("/etc/"), command);
    }
  }

  sealed class PreviewHost() : WindowsHost(WindowsServiceTests.Instance)
  {
    public override IEnumerable<IServiceHost> Discover() => [];
    public override ServiceUnit Read(bool preview, bool discovery = false) => null;
    public override string Source => "native";
    public override bool IsAdministrator => false;
    public override void CheckPaths(ServiceUnit unit) { }
  }

  /// <summary>Opt in on a disposable, elevated Windows host with a published native ztblobd.exe.</summary>
  [Test, Category("Service")]
  [NonParallelizable]
  public async Task NativeServiceStartsDrainsUpgradesAndPreservesData()
  {
    var executable = Environment.GetEnvironmentVariable("ZTBLOBD_TEST_WINDOWS_SERVICE");
    if (string.IsNullOrEmpty(executable))
      Assert.Ignore("Set ZTBLOBD_TEST_WINDOWS_SERVICE to a native daemon on a disposable Windows runner.");
    var host = new WindowsHost(Instance);
    Assert.That(host.IsAdministrator, Is.True);
    Assert.That(host.Read(preview: true), Is.Null, "Never modify a pre-existing service.");
    var name = $"ztblobd test {Guid.NewGuid():N}";
    var unit = new ServiceUnit(Instance, Path.Combine(Instance.WindowsBin, name), Path.Combine(Instance.WindowsData, name), Instance.WindowsAccount);
    var secret = Guid.NewGuid().ToString("N");
    int port;
    using (var socket = new TcpListener(IPAddress.Loopback, 0))
    {
      socket.Start();
      port = ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    async Task<string> Run(params string[] args)
    {
      var start = new ProcessStartInfo(executable)
      {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
      };
      if (args[0] == "install")
        start.Environment["ZTBLOBD_ADMIN_PASSWORD"] = secret;
      foreach (var arg in args)
        start.ArgumentList.Add(arg);
      if (args[0] is not ("instances" or "protect-password"))
      {
        start.ArgumentList.Add("--name");
        start.ArgumentList.Add(Instance.Name);
      }
      using var process = Process.Start(start);
      if (args[0] == "protect-password")
        await process.StandardInput.WriteLineAsync(secret);
      process.StandardInput.Close();
      var output = process.StandardOutput.ReadToEndAsync();
      var error = process.StandardError.ReadToEndAsync();
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
      var text = await output + await error;
      Assert.That(text, Does.Not.Contain(secret));
      Assert.That(process.ExitCode, Is.Zero, text);
      return text;
    }

    ValueTask<ZoneTreeBlobClient> Connect() => ZoneTreeBlobClient.ConnectAsync(new()
    {
      Host = "127.0.0.1", Port = port, UserName = "admin", Password = secret
    });

    async Task CheckAsync(ZoneTreeBlobClient client)
    {
      await using var download = await (await client.GetContainerAsync("files")).DownloadAsync("sample");
      using var reader = new StreamReader(download.Content);
      Assert.That(await reader.ReadToEndAsync(), Is.EqualTo("kept"));
    }

    try
    {
      string[] install = ["install", "--non-interactive", "--data", unit.Data, "--bin-dir", unit.BinDir,
          "--listen", $"127.0.0.1:{port}", "--no-start", "--no-autostart"];
      await Run([.. install, "--dry-run"]);
      Assert.That(Directory.Exists(unit.Data), Is.False);
      await Run(install);
      Assert.That(host.Read(preview: true), Is.EqualTo(unit));
      Assert.That(host.Active, Is.False);
      Assert.That(await Run("instances"), Does.Contain(Instance.Name).And.Contain(unit.Data));
      var service = WindowsAccount.Sid(unit.User);
      Assert.That(WindowsPaths.HasPrivateAccess(unit, service), Is.True);
      await Run("start");
      Assert.That(await Run("status"), Does.Contain("Running").And.Contain("Manual").And.Contain(unit.Data));
      await Run("install", "--non-interactive");
      Assert.That(await Run("status"), Does.Contain("Automatic"));
      await using (var client = await Connect())
      {
        await (await client.CreateContainerAsync("files")).UploadAsync("sample", "kept"u8.ToArray());
        await client.Backups.CreateAsync("safe");
      }
      await Run("restart");
      await Run("upgrade", "--non-interactive");
      await using (var client = await Connect())
      {
        await CheckAsync(client);
        await client.DrainAsync();
      }
      using (var controller = new ServiceController(Instance.Id))
        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));

      // The service reads a password file that an administrator makes for it.
      var password = Path.Combine(unit.Data, "backup-password");
      await Run("protect-password", "--for", Instance.Name, password);
      Assert.That(new FileInfo(password).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
          .Any(rule => rule.IdentityReference.Equals(service)), Is.True);
      var vault = Path.Combine(unit.Data, "pulled");
      File.WriteAllText(unit.Root.ConfigFile, $$"""
          {"Port":{{port}},"Pull":[{"Server":"127.0.0.1:{{port}}","User":"admin","PasswordFile":"backup-password","Directory":"pulled","Interval":"01:00:00"}]}
          """);
      await Run("start");
      await using (var client = await Connect())
        await CheckAsync(client);
      await Server.Tests.TestServer.WaitUntilAsync(() => Directory.Exists(Path.Combine(vault, "points")) && Directory.GetFiles(Path.Combine(vault, "points")).Length != 0);
      await Run("stop");
      Assert.That(await Run("logs"), Does.Contain("listening on").And.Contain("Closing storage"));

      // Someone took the permissions of the service away. Another install gives them back.
      var broken = new DirectorySecurity();
      broken.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
      broken.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
          InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
      new DirectoryInfo(unit.Root.Metadata).SetAccessControl(broken);
      Assert.That(WindowsPaths.HasPrivateAccess(unit, service), Is.False);
      await Run("install", "--non-interactive", "--grant-data-access");
      Assert.That(WindowsPaths.HasPrivateAccess(unit, service), Is.True);
      await using (var client = await Connect())
        await CheckAsync(client);

      await Run("uninstall", "--non-interactive");
      Assert.That(File.Exists(unit.Executable), Is.False);
      Assert.That(unit.Root.IsInitialized, Is.True);
    }
    finally
    {
      if (host.Read(preview: true) == unit)
        await Run("uninstall", "--non-interactive");
      if (Directory.Exists(unit.Data))
        Directory.Delete(unit.Data, recursive: true);
      if (Directory.Exists(unit.BinDir))
        Directory.Delete(unit.BinDir, recursive: true);
    }
  }
}
