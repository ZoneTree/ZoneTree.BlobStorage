using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon.Tests;

/// <summary>Opt in on a disposable host. Only the two services created here are ever managed.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class NativeInstanceTests
{
  [Test, Category("Systemd")]
  [NonParallelizable]
  public async Task NamedServicesRunInSeparateProcessesAndKeepSessionsIsolated()
  {
    var executable = Environment.GetEnvironmentVariable("ZTBLOBD_TEST_LINUX_SERVICE");
    if (string.IsNullOrEmpty(executable))
      Assert.Ignore("Requires the native service test environment on a disposable runner.");
    var names = new[] { "first", "second" }.Select(prefix => new ServiceInstance(prefix + Guid.NewGuid().ToString("N")[..8])).ToArray();
    const string serviceUser = "ztblobd-ci";
    var passwords = names.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
    var ports = new int[2];
    using (var first = new TcpListener(IPAddress.Loopback, 0))
    using (var second = new TcpListener(IPAddress.Loopback, 0))
    {
      first.Start();
      second.Start();
      ports[0] = ((IPEndPoint)first.LocalEndpoint).Port;
      ports[1] = ((IPEndPoint)second.LocalEndpoint).Port;
    }
    var installed = new Stack<int>();
    Task<string> Run(int index, string command, params string[] args) => RunExpecting(0, index, command, args);
    async Task<string> RunExpecting(int exitCode, int index, string command, params string[] args)
    {
      var start = new ProcessStartInfo("/usr/bin/sudo")
      {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        ArgumentList = { "-n", executable }
      };
      start.ArgumentList.Add(command);
      if (command != "instances")
      {
        start.ArgumentList.Add("--name");
        start.ArgumentList.Add(names[index].Name);
      }
      foreach (var arg in args)
        start.ArgumentList.Add(arg);
      using var process = Process.Start(start);
      process.StandardInput.Close();
      var stdout = process.StandardOutput.ReadToEndAsync();
      var stderr = process.StandardError.ReadToEndAsync();
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
      var text = await stdout + await stderr;
      foreach (var password in passwords)
        Assert.That(text, Does.Not.Contain(password));
      Assert.That(process.ExitCode, Is.EqualTo(exitCode), text);
      return text;
    }
    async Task<string> Row(int index) =>
        (await Run(0, "instances")).Split('\n').Single(line => line.StartsWith(names[index].Name + " ", StringComparison.Ordinal));

    ValueTask<ZoneTreeBlobClient> Connect(int index, int credential) => ZoneTreeBlobClient.ConnectAsync(new ZoneTreeBlobClientOptions
    {
      Host = "127.0.0.1", Port = ports[index], UserName = "admin", Password = passwords[credential]
    });

    try
    {
      var before = await Run(0, "instances");
      for (var i = 0; i < names.Length; i++)
      {
        Assert.That(before, Does.Not.Contain(names[i].Name));
        var secret = Path.Combine(Path.GetTempPath(), $"zt-{Guid.NewGuid():N}.txt");
        try
        {
          var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
          options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
          await using (var file = new FileStream(secret, options))
            await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(passwords[i]));
          await Run(i, "install", "--non-interactive", "--no-autostart", "--service-user", serviceUser, "--admin-password-file", secret,
              "--listen", $"127.0.0.1:{ports[i]}");
          installed.Push(i);
        }
        finally
        {
          File.Delete(secret);
        }
      }

      var rows = (await Run(0, "instances")).Split('\n');
      var pids = new HashSet<int>();
      for (var i = 0; i < names.Length; i++)
      {
        var row = rows.Single(line => line.StartsWith(names[i].Name + " ", StringComparison.Ordinal));
        var fields = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(fields[1], Is.EqualTo("Running"));
        Assert.That(fields[2], Is.EqualTo("Manual"));
        Assert.That(int.TryParse(fields[3], out var pid) && pid > 0 && pids.Add(pid), Is.True, row);
        Assert.That(row, Does.Contain($"127.0.0.1:{ports[i]}"));
        Assert.That(await Run(i, "status"), Does.Contain(serviceUser).IgnoreCase);
        await using var client = await Connect(i, i);
        var files = await client.CreateContainerAsync("files");
        await files.UploadAsync("sample", new byte[] { (byte)i });
      }
      await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => { await using var denied = await Connect(1, 0); });
      static async Task AssertSample(ZoneTreeBlobClient client, int expected)
      {
        var files = await client.GetContainerAsync("files");
        await using var download = await files.DownloadAsync("sample");
        Assert.That(download.Content.ReadByte(), Is.EqualTo(expected));
      }
      await using var firstClient = await Connect(0, 0);
      await Run(1, "stop");
      await AssertSample(firstClient, 0);
      await Run(1, "start");
      await Run(1, "upgrade", "--non-interactive");
      await using (var secondClient = await Connect(1, 1))
        await AssertSample(secondClient, 1);

      // Disable drains and blocks every start until enable, which restores the boot setting and starts nothing.
      await Run(1, "disable");
      Assert.That(await RunExpecting(1, 1, "start"), Does.Contain("is disabled"));
      Assert.That(await Row(1), Does.Match(@"\sStopped\s+Disabled\s"));
      await Run(1, "autostart", "on");
      Assert.That(await Row(1), Does.Match(@"\sStopped\s+Disabled\s"));
      await Run(1, "enable");
      Assert.That(await Row(1), Does.Match(@"\sStopped\s+Automatic\s"));
      await Run(1, "start");
      await Run(1, "autostart", "off");
      Assert.That(await Row(1), Does.Match(@"\sRunning\s+Manual\s"));
      await using (var secondClient = await Connect(1, 1))
        await AssertSample(secondClient, 1);
      await AssertSample(firstClient, 0);
      await Run(1, "uninstall", "--non-interactive");
      installed.Pop();
      await AssertSample(firstClient, 0);
      Assert.That(await Run(0, "instances"), Does.Contain(names[0].Name).And.Not.Contain(names[1].Name));
    }
    finally
    {
      while (installed.TryPop(out var index))
        await Run(index, "uninstall", "--non-interactive");
    }
  }
}
