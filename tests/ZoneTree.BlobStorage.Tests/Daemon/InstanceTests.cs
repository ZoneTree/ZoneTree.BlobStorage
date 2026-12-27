using System.Net;
using System.Net.Sockets;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

public sealed class InstanceTests
{
  [TestCase("")]
  [TestCase("../sales")]
  [TestCase("two words")]
  [TestCase("a/b")]
  [TestCase("a\\b")]
  [TestCase("ab\nc")]
  [TestCase("sales.")]
  [TestCase("--no-start")]
  public void InvalidNamesAreRejectedBeforeDiscovery(string name) =>
      Assert.Throws<ArgumentException>(() => new ServiceOptions("install", ["--name", name]));

  [Test]
  public void EveryServiceCommandSelectsOneExplicitOrDefaultInstance()
  {
    Assert.That(new ServiceInstance("7.App_1").Name, Is.EqualTo("7.app_1"));
    var selected = new ServiceInstance("sales-2");
    foreach (var command in new[] { "install", "upgrade", "uninstall", "start", "stop", "restart", "status", "logs" })
    {
      Assert.That(new ServiceOptions(command, []).Instance, Is.EqualTo(ServiceInstance.Default));
      Assert.That(new ServiceOptions(command, ["--name=default"]).Instance, Is.EqualTo(ServiceInstance.Default));
      Assert.That(new ServiceOptions(command, ["--name", "sales-2"]).Instance, Is.EqualTo(selected));
      Assert.Throws<ArgumentException>(() => new ServiceOptions(command, ["--name=a", "--name", "b"]));
    }
    Assert.Throws<ArgumentException>(() => new ServiceOptions("instances", ["--name", "sales-2"]));
    Assert.That(selected.UnitName, Is.EqualTo("ztblobd-sales-2.service"));
  }

  const string Store = "/.store/zonetree.blobstorage.server.daemon/1.0.8/zonetree.blobstorage.server.daemon.linux-x64/1.0.8/tools/any/linux-x64/ztblobd";

  // sudo searches only its secure_path, never a per-user directory such as ~/.dotnet/tools.
  [TestCase("ztblobd", "/home/u/.dotnet/tools" + Store, "/home/u/.dotnet/tools/ztblobd", ExpectedResult = "/home/u/.dotnet/tools/ztblobd")]
  [TestCase("ztblobd", "/opt/my tools" + Store, "/opt/my tools/ztblobd", ExpectedResult = "'/opt/my tools/ztblobd'")]
  [TestCase("ztblobd", "/home/u/.dotnet/tools" + Store, null, ExpectedResult = "/home/u/.dotnet/tools" + Store)]
  [TestCase("ztblobd", "/home/u/bin/ztblobd", null, ExpectedResult = "/home/u/bin/ztblobd")]
  [TestCase("ztblobd", "/usr/local/bin/ztblobd", null, ExpectedResult = "ztblobd")]
  [TestCase("./ztblobd", "/srv/release/ztblobd", null, ExpectedResult = "./ztblobd")]
  [TestCase("ztblobd", "/usr/lib/dotnet/dotnet", null, ExpectedResult = "ztblobd")]
  [TestCase("ztblobd", null, null, ExpectedResult = "ztblobd")]
  [Platform("Linux")]
  public string SudoRunsTheToolThroughAPathItFinds(string executable, string processPath, string link) =>
      Cli.SudoInvocation(executable, processPath, path => path == link);

  [Test]
  public void InstallHelpShowsDefaultsForTheSelectedInstance()
  {
    using var output = new StringWriter();
    var ui = new CliTerminal(output, output, null, null, false, false);
    Assert.That(ServiceCommand.Run("install", ["--name", "sales", "--help"], _ => null, terminal: ui), Is.Zero);
    var instance = new ServiceInstance("sales");
    var path = OperatingSystem.IsWindows() ? instance.WindowsData : instance.LinuxData;
    var help = string.Join(' ', output.ToString().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
    Assert.That(help, Does.Contain(path).And.Contain("--name").And.Contain("--listen"));
  }

  [Test]
  public void OnlyRecognizedServiceNamesAreDiscovered()
  {
    string[] units = ["ztblobd-one.service", "unrelated.service", "ztblobd-@.service", "ztblobd-two.socket",
        "ztblobd-.service", "ztblobd-three.service.tmp", "ztblobd-default.service"];
    Assert.That(InstanceCatalog.Names(units, ServiceInstance.Prefix, ".service").Select(x => x.Name),
        Is.EqualTo(new[] { "one", "default" }));
    Assert.That(InstanceCatalog.Names(["ztblobd-one"], ServiceInstance.Prefix, "").Single().Name, Is.EqualTo("one"));
  }

  [Test]
  public void ConflictsRespectAddressFamiliesAndDirectoryBoundaries()
  {
    var tcp = new IPEndPoint(IPAddress.Loopback, 7800);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.Any, tcp.Port)), Is.True);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.IPv6Any, tcp.Port)), Is.True);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.Loopback.MapToIPv6(), tcp.Port)), Is.True);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.IPv6Loopback, tcp.Port)), Is.False);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.Any, 7801)), Is.False);
    Assert.That(InstanceCatalog.Conflict(tcp, new UnixDomainSocketEndPoint("/test.sock")), Is.False);
    var root = Path.GetFullPath("sales");
    Assert.That(InstanceCatalog.Overlap(root, Path.Combine(root, "data")), Is.True);
    Assert.That(InstanceCatalog.Overlap(root, root + "-2"), Is.False);
  }
}
