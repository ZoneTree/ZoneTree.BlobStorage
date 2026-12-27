using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ZoneTree.BlobStorage.Server.Tests;
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server;

internal sealed class DaemonCheck(string executable)
{
  const string Password = "daemon-test-password";
  static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

  internal async Task RunAsync(string directory)
  {
    var data = Path.Combine(directory, "data");
    var restored = Path.Combine(directory, "restored");
    await CommandAsync(true, "init", "--data", data, "--port", "0", "--unix", "s",
        "--max-concurrent-handlers", "1", "--storage-synchronous", "full",
        "--metrics-listen", "127.0.0.1:0", "--metrics-containers",
        "--storage-disk-segment-options-default-sparse-array-step-size", "128",
        "--storage-maintainer-options-periodic-compaction-interval", "00:30:00",
        "--storage-write-ahead-log-options-maximum-chunk-size", "32MiB");
    var metadata = Path.Combine(data, "storage", "metadata");
    if (File.Exists(Path.Combine(data, "users.json")) || !LocalFiles.IsPrivateDirectory(metadata))
      throw new InvalidDataException("Expected private, verifier-only login storage.");
    await CommandAsync(false, "init", "--data", data);
    await CommandAsync(true, "user", "--data", data, "--user", "reader");

    await using (var server = await ZoneTreeBlobServer.StartAsync(new()
    {
      DataDirectory = Path.Combine(data, "storage"),
      EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)]
    }))
    {
      await CommandAsync(false, "run", "--data", data);
      var port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
      await using var reader = await ZoneTreeBlobClient.ConnectAsync(new() { UserName = "reader", Password = Password, Port = port });
      await using var admin = await ZoneTreeBlobClient.ConnectAsync(new() { UserName = "admin", Password = Password, Port = port });
      await admin.CreateContainerAsync("docs");
      await server.SyncWalAsync();
    }

    var content = new byte[1048579];
    new Random(42).NextBytes(content);
    var daemonPort = 0;
    await ServeAsync(data, async client =>
    {
      await CommandAsync(false, "run", "--data", data);
      await CommandAsync(true, "user", "list", "--data", data);
      await CommandAsync(true, "user", "create", "worker", "--data", data, "--create-containers");
      await CommandAsync(false, "user", "create", "worker", "--data", data);
      await CommandAsync(true, "user", "permissions", "worker", "--data", data, "--administrator=false", "--create-containers=false", "--back-up=true");
      await CommandAsync(true, "user", "password", "worker", "--data", data);
      await CommandAsync(true, "user", "disable", "worker", "--data", data);
      var worker = (await client.GetUsersAsync()).Single(u => u.Name == "worker");
      if (worker.IsAdmin || worker.CanCreate || !worker.CanBackUp || !worker.IsDisabled)
        throw new InvalidDataException("Unexpected account grants after online changes.");
      await CommandAsync(true, "user", "enable", "worker", "--data", data);
      await CommandAsync(true, "user", "disconnect", "worker", "--data", data);
      await CommandAsync(true, "user", "delete", "worker", "--data", data);
      await CommandAsync(false, "user", "disable", "admin", "--data", data);
      if ((await client.GetUsersAsync()).Any(u => u.Name == "worker"))
        throw new InvalidDataException("Deleted account is still listed.");
      // The daemon has no ICU and this program does. Both have to read a password the same way.
      const string unusual = "pa\u0308ssword\u00b2\u00b5\ufb01";
      var secret = Path.Combine(directory, "unusual.password");
      WritePrivate(secret, unusual + "\n");
      await CommandAsync(true, "user", "create", "unusual", "--data", data, "--password-file", secret);
      await using (await ZoneTreeBlobClient.ConnectAsync(new() { UserName = "unusual", Password = unusual, Port = daemonPort }))
        await CommandAsync(true, "user", "list", "--data", data);
      await CommandAsync(true, "user", "delete", "unusual", "--data", data);
      var container = await client.GetContainerAsync("docs");
      await container.UploadAsync("sample", content);
      await client.SyncWalAsync();
      await CommandAsync(true, "sync-wal", "--data", data);
      await CommandAsync(true, "maintenance", "status", "--data", data);
      await CommandAsync(true, "checkpoint", "--wait", "--data", data);
      if ((await client.Maintenance.GetStatusAsync()).DiskSegmentRecordCount == 0)
        throw new InvalidDataException("A completed metadata checkpoint left no disk records.");
      await container.UploadAsync("discard", content);
      await container.DeleteAsync("discard");
      var before = (await container.GetStatisticsAsync()).StoredBytes;
      await CommandAsync(false, "compact", "--metadata-only", "--volumes-only", "--data", data);
      await CommandAsync(true, "compact", "--metadata-only", "--data", data);
      if ((await container.GetStatisticsAsync()).StoredBytes != before)
        throw new InvalidDataException("Metadata compaction moved a blob volume.");
      await CommandAsync(true, "compact", "--volumes-only", "--data", data);
      if ((await container.GetStatisticsAsync()).StoredBytes >= before)
        throw new InvalidDataException("Volume compaction left the deleted blob in storage.");
      await CommandAsync(true, "compact", "--data", data);
      await CommandAsync(true, "backup", "--data", data, "--name", "live");
      await container.UploadAsync("sample", new byte[] { 1 });
    }, CheckMetricsAsync, hasReader: true, started: value => daemonPort = value);
    var backups = Path.Combine(data, "storage", "backups");
    await CommandAsync(true, "backup", "verify", "--from", backups, "--name", "live");
    await CommandAsync(false, "restore", "--from", backups, "--name", "none", "--data", restored, "--port", "0");
    await CommandAsync(true, "restore", "--from", backups, "--name", "live", "--data", restored, "--port", "0");
    var writes = Enumerable.Range(0, 16).Select(i => (Name: $"volume-{i}", Bytes: content.AsMemory(i, 200003))).ToArray();
    await ServeAsync(restored, async client =>
    {
      var container = await client.GetContainerAsync("docs");
      await using var opened = await container.DownloadAsync("sample");
      using var memory = new MemoryStream();
      await opened.Content.CopyToAsync(memory);
      if (!content.AsSpan().SequenceEqual(memory.ToArray()))
        throw new InvalidDataException("Restored data differs from the original backup.");
      await container.UploadAsync("small-volume", content.AsMemory(0, 65536));
      await Task.WhenAll(writes.Select(write => container.UploadAsync(write.Name, write.Bytes))).WaitAsync(Timeout);
      await client.SyncWalAsync();
      // Leave the following Normal writes without an explicit sync.
      await container.UploadAsync("before-crash", content);
      await container.UploadAsync("inline", "last"u8.ToArray());
    }, crash: true);
    await ServeAsync(restored, async client =>
    {
      var container = await client.GetContainerAsync("docs");
      foreach (var write in writes)
      {
        await using var download = await container.DownloadAsync(write.Name);
        using var buffer = new MemoryStream();
        await download.Content.CopyToAsync(buffer);
        if (!write.Bytes.Span.SequenceEqual(buffer.ToArray()))
          throw new InvalidDataException($"Synced {write.Name} changed after an abrupt shutdown.");
      }
      await using var small = await container.DownloadAsync("small-volume");
      var synced = new byte[65536];
      await small.Content.ReadExactlyAsync(synced);
      if (!content.AsSpan(0, synced.Length).SequenceEqual(synced))
        throw new InvalidDataException("A synced small volume write changed after an abrupt shutdown.");
      await using var inline = await container.DownloadAsync("inline");
      var bytes = new byte[4];
      await inline.Content.ReadExactlyAsync(bytes);
      if (!bytes.AsSpan().SequenceEqual("last"u8))
        throw new InvalidDataException("An acknowledged inline write changed after an abrupt shutdown.");
      await using var opened = await container.DownloadAsync("before-crash");
      using var memory = new MemoryStream();
      await opened.Content.CopyToAsync(memory);
      if (!content.AsSpan().SequenceEqual(memory.ToArray()))
        throw new InvalidDataException("An acknowledged upload changed after an abrupt shutdown.");
    });
    var embedded = Path.Combine(directory, "embedded");
    await ZoneTreeBlobServer.InitializeAsync(Path.Combine(embedded, "storage"),
        ZoneTreeBlobUser.Create("admin", Password, isAdmin: true));
    File.WriteAllText(Path.Combine(embedded, "ztblobd.json"), """{"Port":0}""");
    await ServeAsync(embedded, client => client.CreateContainerAsync("from-daemon"));
    var shared = Path.Combine(directory, "shared");
    await CommandAsync(true, "init", "--data", shared, "--port", "0", "--allow-unencrypted-tcp",
        "--allow-anonymous-access", "--allow-anonymous-container-creation");
    await ServeAsync(shared, client => client.CreateContainerAsync("private"), checkAnonymous: true);
    await CheckTransportAsync(Path.Combine(directory, "auth"));
    await CheckRemoteBackupsAsync(directory);
    await CheckPullsAsync(directory);
    await CheckBlobCommandsAsync(directory);
    Console.WriteLine("Online account management, shared embedded and daemon accounts, exclusive lock, TCP, Unix socket, metrics, online backup, shutdown, restore and crash recovery passed.");
  }

  // One daemon backs up to another on a schedule. The other then restores on its own, as after the loss of the first.
  async Task CheckRemoteBackupsAsync(string directory)
  {
    var vault = Path.Combine(directory, "vault");
    var source = Path.Combine(directory, "source");
    var rebuilt = Path.Combine(directory, "rebuilt");
    var secret = Path.Combine(directory, "backup.password");
    WritePrivate(secret, Password + "\n");
    // The daemon refuses a password that others can read, and takes a plain or an encrypted one.
    if (!OperatingSystem.IsWindows())
    {
      File.SetUnixFileMode(secret, (UnixFileMode)0b110_100_100);
      await CommandAsync(false, "init", "--data", Path.Combine(directory, "refused"), "--admin-password-file", secret);
      File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    var content = new byte[9 * 1024 * 1024];
    new Random(7).NextBytes(content);
    await CommandAsync(true, "init", "--data", vault, "--port", "0");
    var vaultPort = 0;
    await ServeAsync(vault, async client =>
    {
      await client.CreateUserAsync("source", Password);
      // The login needs no more than its container.
      await client.CreateContainerAsync("source-backup", new()
      {
        ExcludedFromBackups = true,
        Permissions = new() { Principals = new Dictionary<string, BlobPermissions> { ["source"] = BlobPermissions.Read | BlobPermissions.Write } }
      });
      var server = $"127.0.0.1:{vaultPort}";
      string[] from = ["--from-server", server, "--from-container", "source-backup", "--from-user", "source", "--from-password-file", secret];
      await CommandAsync(false, "init", "--data", source, "--backup-server", server);
      await CommandAsync(true, "init", "--data", source, "--port", "0", "--unix", "s", "--backup-server", server, "--backup-container", "source-backup",
          "--backup-user", "source", "--backup-password-file", secret, "--backup-interval", "00:00:01", "--backup-keep-last", "2",
          "--backup-maximum-bytes-per-second", "200MiB");
      await ServeAsync(source, async owner =>
      {
        var files = await owner.CreateContainerAsync("files");
        await files.UploadAsync("large", content);
        await CommandAsync(true, "backup", "--data", source, "--name", "asked");
        for (var i = 0; (await owner.Backups.ListAsync()).Count < 3; ++i)
          await Task.Delay(i < 300 ? 100 : throw new TimeoutException("The schedule created no backups."));
        await CommandAsync(true, "backup", "list", "--data", source);
        await CommandAsync(true, "backup", "verify", "--data", source, "--name", "asked");
        await CommandAsync(false, "backup", "--data", source, "--name", "asked");
      });
      await CommandAsync(true, ["backup", "list", .. from]);
      await CommandAsync(true, ["backup", "verify", .. from]);
      await CommandAsync(false, ["backup", "delete", "--name", "asked", .. from]);
      await CommandAsync(true, ["restore", "--data", rebuilt, "--port", "0", "--name", "asked", .. from]);
    }, started: port => vaultPort = port);
    await ServeAsync(rebuilt, async client =>
    {
      await using var download = await (await client.GetContainerAsync("files")).DownloadAsync("large");
      using var restored = new MemoryStream();
      await download.Content.CopyToAsync(restored);
      if (!content.AsSpan().SequenceEqual(restored.ToArray()))
        throw new InvalidDataException("A blob restored from another daemon differs.");
    });
    Console.WriteLine("Scheduled backups to another daemon, their retention and checks, and a restore from there passed.");
  }

  // A daemon at home backs up one that knows nothing of it, by command and on a schedule.
  async Task CheckPullsAsync(string directory)
  {
    var media = Path.Combine(directory, "media");
    var home = Path.Combine(directory, "home");
    var pulled = Path.Combine(directory, "pulled");
    var rebuilt = Path.Combine(directory, "rebuilt-pull");
    var secret = Path.Combine(directory, "backup.password");
    await CommandAsync(false, "protect-password", secret);
    await CommandAsync(true, "protect-password", secret, "--replace");
    if (File.ReadAllText(secret).Contains(Password, StringComparison.Ordinal))
      throw new InvalidDataException("The password file is not encrypted.");
    var content = new byte[9 * 1024 * 1024];
    new Random(8).NextBytes(content);
    await CommandAsync(true, "init", "--data", media, "--port", "0");
    await CommandAsync(true, "init", "--data", home, "--port", "0");
    var port = 0;
    await ServeAsync(media, async client =>
    {
      await client.CreateUserAsync("keeper", Password, new() { CanBackUp = true });
      await (await client.CreateContainerAsync("files")).UploadAsync("large", content);
      string[] pull = ["backup", "pull", "--server", $"127.0.0.1:{port}", "--user", "keeper", "--password-file", secret, "--directory", pulled];
      // No one is at the terminal to see that the directory is new.
      await CommandAsync(false, pull);
      await CommandAsync(true, [.. pull, "--take-over", "--name", "first"]);
      await CommandAsync(true, [.. pull, "--name", "second"]);
      await CommandAsync(true, "backup", "delete", "--from", pulled, "--name", "first");
      await CommandAsync(true, "backup", "verify", "--from", pulled, "--remove-damaged");
      File.WriteAllText(Path.Combine(home, "ztblobd.json"), $$"""
        {"Port":0,"Pull":[{"Server":"127.0.0.1:{{port}}","User":"keeper","PasswordFile":"../backup.password","Directory":"{{JsonEncodedText.Encode(pulled)}}","Interval":"00:00:01","KeepLast":2}]}
        """);
      await ServeAsync(home, async _ =>
      {
        for (var i = 0; Directory.GetFiles(Path.Combine(pulled, "points")).Length < 3; ++i)
          await Task.Delay(i < 300 ? 100 : throw new TimeoutException("The schedule pulled no backups."));
      });
      await CommandAsync(true, "restore", "--data", rebuilt, "--port", "0", "--from", pulled);
    }, started: found => port = found);
    await ServeAsync(rebuilt, async client =>
    {
      await using var download = await (await client.GetContainerAsync("files")).DownloadAsync("large");
      using var restored = new MemoryStream();
      await download.Content.CopyToAsync(restored);
      if (!content.AsSpan().SequenceEqual(restored.ToArray()))
        throw new InvalidDataException("A blob restored from a pulled backup differs.");
    });
    Console.WriteLine("Backups pulled from another daemon by command and on a schedule, and a restore from there passed.");
  }

  static void WritePrivate(string path, string text)
  {
    using var file = LocalFiles.OpenPrivateFile(path, FileMode.CreateNew, FileAccess.Write);
    file.Write(Encoding.UTF8.GetBytes(text));
  }

  Process Start(params string[] args)
  {
    var info = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false };
    foreach (var arg in args)
      info.ArgumentList.Add(arg);
    return Process.Start(info);
  }

  /// <summary>Checks the commands on blobs with the real standard input and output, over a Unix socket.</summary>
  async Task CheckBlobCommandsAsync(string directory)
  {
    var (data, files, secret) = (Path.Combine(directory, "commands"), Path.Combine(directory, "files"), Path.Combine(directory, "login.password"));
    WritePrivate(secret, Password + "\n");
    Directory.CreateDirectory(Path.Combine(files, "sub"));
    var content = new byte[5_000_000];
    new Random(7).NextBytes(content);
    File.WriteAllBytes(Path.Combine(files, "sub", "large"), content);
    File.WriteAllText(Path.Combine(files, "small"), "small");
    await CommandAsync(true, "init", "--data", data, "--port", "0", "--unix", "s");
    await ServeAsync(data, async _ =>
    {
      string[] server = ["--data", data];
      await CommandAsync(true, ["container", "create", "media", "--versioning", .. server]);
      await CommandAsync(true, ["blob", "upload", files, "media/up/", .. server]);
      await CommandAsync(true, ["blob", "download", "media/up/", Path.Combine(directory, "down"), .. server]);
      if (!content.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(directory, "down", "sub", "large"))))
        throw new InvalidDataException("A file changed on its way through the commands.");
      // The line on standard input is the content here, and the password comes from the file.
      await CommandAsync(true, ["blob", "upload", "-", "media/piped", "--password-file", secret, .. server]);
      if (await CommandAsync(true, ["blob", "download", "media/piped", "-", .. server]) != Password + Environment.NewLine)
        throw new InvalidDataException("Content changed on its way through a pipe.");
      await CommandAsync(false, ["blob", "delete", "media/up/", .. server]);
      await CommandAsync(true, ["blob", "delete", "media/up/", "--recursive", .. server]);
      if (!(await CommandAsync(true, ["blob", "list", "media", .. server])).TrimEnd().EndsWith("piped", StringComparison.Ordinal))
        throw new InvalidDataException("The listing is not of what is left.");
    });
    Console.WriteLine("Blob and container commands with files and pipes passed.");
  }

  async Task<string> CommandAsync(bool success, params string[] args)
  {
    using var process = Start(args);
    try
    {
      process.StandardInput.WriteLine(Password);
      if (args is ["user", "create" or "password", ..])
        process.StandardInput.WriteLine("worker-password");
      process.StandardInput.Close();
      var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(Timeout);
      await process.WaitForExitAsync().WaitAsync(Timeout);
      if ((process.ExitCode == 0) != success)
        throw new InvalidOperationException($"Unexpected exit code {process.ExitCode} for {args[0]}. {output}");
      return output;
    }
    finally { if (!process.HasExited) process.Kill(); }
  }

  async Task CheckTransportAsync(string data)
  {
    // On Linux, a program on this machine logs in as its user. Elsewhere it needs the password.
    var user = OperatingSystem.IsLinux() ? Environment.UserName : "admin";
    string[] peers = OperatingSystem.IsLinux() ? ["--unix-peer-logins"] : [];
    using var authority = TestCertificates.Authority("Native test CA");
    using var tls = TestCertificates.Server(authority);
    using var client = TestCertificates.Client(authority, "native-client");
    using var root = TestCertificates.Public(authority);
    var ca = data + ".ca";
    var serverPem = data + ".pem";
    var clientPem = data + ".client";
    File.WriteAllText(ca, root.ExportCertificatePem());
    WritePem(serverPem, tls);
    WritePem(clientPem, client);
    await CommandAsync(true, ["init", "--data", data, "--admin", user, "--unix", "s", "--port", "0", .. peers,
        "--tls-certificate", serverPem, "--tls-client-certificates", "verify-full", "--tls-client-ca", ca, "--drain-timeout", "5"]);
    using var process = Start("run", "--data", data);
    try
    {
      const string prefix = "ztblobd listening on ";
      string line;
      do
        line = await process.StandardOutput.ReadLineAsync().WaitAsync(Timeout) ?? throw new IOException("Missing TLS listener.");
      while (!line.StartsWith(prefix, StringComparison.Ordinal));
      var port = IPEndPoint.Parse(line[prefix.Length..].Split(',')[0]).Port;
      await CommandAsync(true, "user", "create", "native-client", "--data", data, "--certificate-only", "--administrator");
      await using var remote = await ZoneTreeBlobClient.ConnectAsync(new()
      {
        UserName = "native-client", Port = port, TlsRootCertificate = root, TlsClientCertificate = client
      });
      if (!(await remote.GetUsersAsync()).Any(u => u.Name == "native-client" && u.IsCertificateOnly))
        throw new InvalidDataException("Expected a certificate-only administrator.");
      // The daemon picked an ephemeral port. Give the CLI that port and only the public CA and client credentials.
      var config = Path.Combine(data, "online.json");
      File.WriteAllText(config, $$"""{"Port":{{port}}}""");
      await CommandAsync(true, "drain", "--config", config, "--admin", "native-client", "--timeout", "2",
          "--tls-client-certificate", clientPem, "--tls-root-certificate", ca, "--certificate-login");
      await process.WaitForExitAsync().WaitAsync(Timeout);
      if (process.ExitCode != 0)
        throw new InvalidOperationException("Administrative drain failed.");
      Console.WriteLine($"{(OperatingSystem.IsLinux() ? "Linux peer login" : "Unix socket login")}, mutual TLS, certificate-only accounts and administrative drain passed.");
    }
    finally { if (!process.HasExited) process.Kill(); }

    static void WritePem(string file, X509Certificate2 certificate)
    {
      using var key = certificate.GetECDsaPrivateKey();
      File.WriteAllText(file, certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
    }
  }

  // Windows has no signal that one program sends to another.
  static async Task DrainAsync(int port)
  {
    await using var client = await ZoneTreeBlobClient.ConnectAsync(new() { UserName = "admin", Password = Password, Port = port });
    await client.DrainAsync();
  }

  static async Task CheckMetricsAsync(string address)
  {
    using var http = new HttpClient { Timeout = Timeout };
    var samples = (await http.GetStringAsync(address)).Split('\n').Where(line => line.Length > 0 && line[0] != '#')
        .Select(line => line.Split(' ')).ToDictionary(parts => parts[0], parts => double.Parse(parts[1], CultureInfo.InvariantCulture));
    foreach (var (name, value) in new Dictionary<string, double>
    {
      ["ztblob_requests_total{operation=\"blob.put\",result=\"ok\"}"] = 3,
      ["ztblob_request_duration_seconds_count{operation=\"blob.put\"}"] = 3,
      ["ztblob_connections_refused_total{reason=\"login\"}"] = 0,
      ["ztblob_backups_total{result=\"ok\"}"] = 1,
      ["ztblob_container_blobs{container=\"docs\"}"] = 1,
      ["ztblob_container_blobs_size_bytes{container=\"docs\"}"] = 1
    })
      if (samples.GetValueOrDefault(name, double.NaN) != value)
        throw new InvalidDataException($"Expected {value} for {name}, not {samples.GetValueOrDefault(name, double.NaN)}.");
    if (!(samples["process_resident_memory_bytes"] > 0 && samples["ztblob_disk_free_bytes"] > 0))
      throw new InvalidDataException("The metrics lack the memory of the process or the space of the disk.");
  }

  async Task ServeAsync(string directory, Func<ZoneTreeBlobClient, Task> test, Func<string, Task> scrape = null, bool crash = false,
      bool hasReader = false, bool checkAnonymous = false, Action<int> started = null)
  {
    using var process = Start("run", "--data", directory);
    try
    {
      const string prefix = "ztblobd listening on ";
      const string metricsPrefix = "ztblobd metrics on ";
      string line, metrics = null, access = null;
      do
      {
        line = await process.StandardOutput.ReadLineAsync().WaitAsync(Timeout) ?? throw new IOException("Daemon stopped before listening.");
        if (line.StartsWith("ztblobd access on ", StringComparison.Ordinal))
          access = line;
        if (line.StartsWith(metricsPrefix, StringComparison.Ordinal))
          metrics = line[metricsPrefix.Length..];
      }
      while (!line.StartsWith(prefix, StringComparison.Ordinal));
      var drain = process.StandardOutput.ReadToEndAsync();
      var endpoint = IPEndPoint.Parse(line[prefix.Length..].Split(',')[0]);
      started?.Invoke(endpoint.Port);
      try
      {
        await using var reader = await ZoneTreeBlobClient.ConnectAsync(new() { UserName = "reader", Password = Password, Port = endpoint.Port });
        if (!hasReader)
          throw new InvalidDataException("A login was restored from a blob backup.");
      }
      catch (UnauthorizedAccessException) when (!hasReader) { }
      await using (var client = await ZoneTreeBlobClient.ConnectAsync(new() { UserName = "admin", Password = Password, Port = endpoint.Port }))
      {
        await test(client);
        if (checkAnonymous)
        {
          if (access?.EndsWith("TCP without TLS, SCRAM or anonymous", StringComparison.Ordinal) != true)
            throw new InvalidDataException("Missing transport and login settings at startup.");
          await using var guest = await ZoneTreeBlobClient.ConnectAsync(new()
          {
            Port = endpoint.Port, Anonymous = true, AllowUnencryptedTcp = true
          });
          var shared = await guest.CreateContainerAsync("shared");
          await shared.UploadAsync("sample", "shared"u8.ToArray());
          if (!(await guest.GetContainerNamesAsync()).SequenceEqual(["shared"]) ||
              (await client.GetContainerPermissionsAsync("shared")).Everyone != (BlobPermissions.Read | BlobPermissions.Write))
            throw new InvalidDataException("Unexpected anonymous container grants.");
        }
        if (scrape != null)
          await scrape(metrics ?? throw new InvalidDataException("The daemon printed no address for its metrics."));
        if (crash)
        {
          process.Kill();
          await process.WaitForExitAsync().WaitAsync(Timeout);
          return;
        }
      }
      if (OperatingSystem.IsWindows())
        await DrainAsync(endpoint.Port);
      else
      {
        using var signal = Process.Start("kill", $"-TERM {process.Id}");
        await signal.WaitForExitAsync().WaitAsync(Timeout);
      }
      await process.WaitForExitAsync().WaitAsync(Timeout);
      if (process.ExitCode != 0)
        throw new InvalidOperationException($"Daemon shutdown failed. {await drain}");
    }
    finally { if (!process.HasExited) process.Kill(); }
  }
}
