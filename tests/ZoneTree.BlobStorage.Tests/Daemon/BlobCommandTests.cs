using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server.Daemon;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class BlobCommandTests
{
  string directory;
  TestServer host;
  IBlobContainer media;
  string output, errors;

  [SetUp]
  public async Task Start()
  {
    directory = Directory.CreateTempSubdirectory("blob-commands-").FullName;
    host = await TestServer.StartAsync(Local("server"));
    media = await host.Storage.CreateContainerAsync("media", new() { Versioning = true });
  }

  [TearDown]
  public async Task Stop()
  {
    await host.DisposeAsync();
    Directory.Delete(directory, recursive: true);
  }

  string Local(string name) => Path.Combine(directory, name);

  string Write(string name, string text = null)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(Local(name)));
    File.WriteAllText(Local(name), text ?? name);
    return Local(name);
  }

  Task<int> RunAsync(params string[] args) => RunAsAsync("ops", args);

  async Task<int> RunAsAsync(string user, params string[] args)
  {
    var port = ((IPEndPoint)host.Server.LocalEndPoints[0]).Port;
    var environment = new Dictionary<string, string>
    {
      ["ZTBLOBD_SERVER"] = $"127.0.0.1:{port}", ["ZTBLOBD_USER"] = user, ["ZTBLOBD_PASSWORD"] = user + "-secret-0123456789"
    };
    var (standard, error) = (Console.Out, Console.Error);
    using var writer = new StringWriter();
    using var errorWriter = new StringWriter();
    Console.SetOut(writer);
    Console.SetError(errorWriter);
    try { return await Cli.RunAsync(args, environment.GetValueOrDefault, default); }
    finally
    {
      Console.SetOut(standard);
      Console.SetError(error);
      (output, errors) = (writer.ToString().ReplaceLineEndings("\n"), errorWriter.ToString().ReplaceLineEndings("\n"));
    }
  }

  async Task<string> TextAsync(string name, IBlobContainer container = null)
  {
    await using var download = await (container ?? media).DownloadAsync(name);
    using var reader = new StreamReader(download.Content);
    return await reader.ReadToEndAsync();
  }

  async Task<string[]> NamesAsync() => await media.EnumerateAsync().Select(blob => blob.Name).ToArrayAsync();

  [Test]
  public async Task FilesAndFoldersGoUpAndComeBack()
  {
    foreach (var name in new[] { "photos/a.jpg", "photos/.hidden", "photos/2026/b c.jpg", "photos/2026/empty", "one.txt" })
      Write(name, name.EndsWith("empty") ? "" : name);

    Assert.That(await RunAsync("blob", "upload", Local("one.txt"), "media", "--content-type", "text/plain", "--metadata", "team=a=b", "--metadata", "x="), Is.Zero, errors);
    var one = await media.GetPropertiesAsync("one.txt");
    Assert.That((one.ContentType, one.Metadata["team"], one.Metadata["x"]), Is.EqualTo(("text/plain", "a=b", "")));
    Assert.That(await RunAsync("blob", "upload", Local("one.txt"), "media/full/name"), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "upload", Local("one.txt"), "media/folder/"), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "upload", Local("photos"), "media/pics"), Is.Zero, errors);
    Assert.That(output, Does.Contain("Uploaded 4 files"));
    Assert.That(await NamesAsync(), Is.EqualTo(new[] { "folder/one.txt", "full/name", "one.txt", "pics/.hidden", "pics/2026/b c.jpg", "pics/2026/empty", "pics/a.jpg" }));

    Assert.That(await RunAsync("blob", "download", "media/pics/", Local("back")), Is.Zero, errors);
    Assert.That(Directory.GetFiles(Local("back"), "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(Local("back"), file).Replace('\\', '/')),
        Is.EquivalentTo(new[] { "a.jpg", ".hidden", "2026/b c.jpg", "2026/empty" }));
    Assert.That(File.ReadAllText(Local("back/2026/b c.jpg")), Is.EqualTo("photos/2026/b c.jpg"));
    Assert.That(await RunAsync("blob", "download", "media", Local("all")), Is.Zero, errors);
    Assert.That(File.ReadAllText(Local("all/full/name")), Is.EqualTo("one.txt"));
    Assert.That(await RunAsync("blob", "download", "media/full/name", Local("back")), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "download", "media/full/name", Local("new/directory/file")), Is.Zero, errors);
    Assert.That(File.ReadAllText(Local("back/name")) + File.ReadAllText(Local("new/directory/file")), Is.EqualTo("one.txtone.txt"));
  }

  [Test]
  public async Task LinksAreFollowedOnlyWhenNamed()
  {
    Write("photos/a.jpg");
    Write("one.txt");
    TestFiles.Link(Local("photos/link"), Local("one.txt"));
    TestFiles.Link(Local("photos/loop"), Local("photos"));
    // Links in a directory are reported, and the other files go up.
    Assert.That(await RunAsync("blob", "upload", Local("photos"), "media/pics"), Is.EqualTo(1));
    Assert.That(errors, Does.Contain($"{Path.Combine("photos", "link")}: It is a link").And.Contain($"{Path.Combine("photos", "loop")}: It is a link")
        .And.Contain("2 files failed"));
    Assert.That(await NamesAsync(), Is.EqualTo(new[] { "pics/a.jpg" }));
    Assert.That(await RunAsync("blob", "upload", Local("photos/link"), "media/linked"), Is.Zero, errors);
    Assert.That(await TextAsync("linked"), Is.EqualTo("one.txt"));

    // A download writes through a link, and a device stays one.
    var kept = Write("kept", "before");
    TestFiles.Link(Local("alias"), kept);
    Assert.That(await RunAsync("blob", "download", "media/linked", Local("alias")), Is.Zero, errors);
    Assert.That((File.ReadAllText(kept), new FileInfo(Local("alias")).LinkTarget), Is.EqualTo(("one.txt", kept)));
    if (!OperatingSystem.IsLinux())
      return;
    TestFiles.Link(Local("null"), "/dev/null");
    Assert.That(await RunAsync("blob", "download", "media/linked", Local("null")), Is.Zero, errors);
  }

  [Test, Platform("Win")]
  public async Task ADownloadOfAFolderRefusesNamesThatWindowsReadsAsOthers()
  {
    foreach (var name in new[] { "f/good", "f/NUL", "f/com1.txt", "f/dot.", "f/space ", "f/a:stream", "f/back\\slash", "f/what?", "f/Good" })
      await media.UploadAsync(name, "text"u8.ToArray());
    Assert.That(await RunAsync("blob", "download", "media/f/", Local("out")), Is.EqualTo(1));
    Assert.That(errors, Does.Contain("8 files failed").And.Contain("in other upper and lower case"));
    Assert.That(Directory.GetFileSystemEntries(Local("out")), Has.Length.EqualTo(1));
  }

  [Test]
  public async Task SkippingLeavesWhatIsThere()
  {
    Write("in/a", "new a");
    Write("in/b", "new b");
    await media.UploadAsync("a", "old a"u8.ToArray());
    Assert.That(await RunAsync("blob", "upload", Local("in"), "media", "--skip-existing"), Is.Zero, errors);
    Assert.That(output, Does.Contain("Uploaded 1 file,").And.Contain("Skipped 1 file"));
    Assert.That((await TextAsync("a"), await TextAsync("b")), Is.EqualTo(("old a", "new b")));

    Write("out/a", "mine");
    Assert.That(await RunAsync("blob", "download", "media/", Local("out"), "--skip-existing"), Is.Zero, errors);
    Assert.That((File.ReadAllText(Local("out/a")), File.ReadAllText(Local("out/b"))), Is.EqualTo(("mine", "new b")));
    // Without it, both ways replace.
    Assert.That(await RunAsync("blob", "upload", Local("in"), "media"), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "download", "media/", Local("out")), Is.Zero, errors);
    Assert.That((await TextAsync("a"), File.ReadAllText(Local("out/a"))), Is.EqualTo(("new a", "new a")));
  }

  [Test]
  public async Task ADownloadNeverLeavesItsDirectoryOrHalfAFile()
  {
    foreach (var name in new[] { "d/../../escaped", "d//double", "d/./dot", "d/good", "d/slash/", "d/nul\0", "d/x/..", "/etc/absolute", "d/good/below" })
      await media.UploadAsync(name, "text"u8.ToArray());
    Assert.That(await RunAsync("blob", "download", "media/d/", Local("a/b/out")), Is.EqualTo(1));
    Assert.That(output, Does.Contain("Downloaded 1 file,"));
    Assert.That(errors, Does.Contain("7 files failed"));
    Assert.That(errors.Contains('\0'), Is.False);
    // Of a blob and a folder with the same name, only one can be a file.
    Assert.That(Directory.GetFiles(Local("a"), "*", SearchOption.AllDirectories), Has.Length.EqualTo(1));
    Assert.That(await RunAsync("blob", "download", "media//etc/", Local("a/etc")), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "download", "media/", Local("a/all")), Is.EqualTo(1));
    Assert.That(File.Exists(Local("escaped")) || File.Exists(Local("a/escaped")), Is.False);

    // A damaged or missing blob leaves the file that was there.
    var kept = Write("kept", "before");
    Assert.That(await RunAsync("blob", "download", "media/none", kept), Is.EqualTo(1));
    var big = new byte[3 * 1024 * 1024];
    new Random(1).NextBytes(big);
    await media.UploadAsync("big", big);
    var damaged = 0;
    var volumes = Directory.GetFiles(host.ContainerDirectory("media"), "*", SearchOption.AllDirectories);
    await host.StopAsync();
    foreach (var volume in volumes)
    {
      using var file = File.Open(volume, FileMode.Open);
      var stored = new byte[file.Length];
      file.ReadExactly(stored);
      if (stored.AsSpan().IndexOf(big.AsSpan(2 * 1024 * 1024, 64)) is >= 0 and var at)
      {
        file.Position = at;
        file.Write(new byte[64]);
        ++damaged;
      }
    }
    Assert.That(damaged, Is.EqualTo(1));
    await host.StartAgainAsync();
    Assert.That(await RunAsync("blob", "download", "media/big", kept), Is.EqualTo(1), "The damage went unseen.");
    Assert.That(File.ReadAllText(kept), Is.EqualTo("before"));
    Assert.That(Directory.GetFiles(directory, ".ztblobd-*", SearchOption.AllDirectories), Is.Empty);
  }

  [Test]
  public async Task ListsFoldersBlobsAndVersions()
  {
    foreach (var name in new[] { "a/1", "a/2", "b", "bad\u001b[31m\nname" })
      await media.UploadAsync(name, new byte[1234]);
    Assert.That(await RunAsync("blob", "list", "media"), Is.Zero, errors);
    var lines = output.TrimEnd('\n').Split('\n');
    Assert.That(lines.Select(line => line[37..]), Is.EqualTo(new[] { "NAME", "a/", "b", @"bad\u001b[31m\u000aname" }));
    Assert.That(lines[2].Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], Is.EqualTo("1234"));
    Assert.That(await RunAsync("blob", "list", "media/a/"), Is.Zero, errors);
    Assert.That(output, Does.Contain("a/1").And.Contain("a/2").And.Not.Contain("bad"));
    Assert.That(await RunAsync("blob", "list", "media", "--recursive"), Is.Zero, errors);
    Assert.That(output.Split('\n'), Has.Length.EqualTo(6));

    // A deleted blob comes back from its version.
    var version = (await media.GetPropertiesAsync("b")).VersionTag;
    Assert.That(await RunAsync("blob", "delete", "media/b"), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "list", "media/b", "--versions"), Is.Zero, errors);
    Assert.That(output, Does.Contain("deleted").And.Contain("earlier").And.Contain(version));
    Assert.That(await RunAsync("blob", "restore", "media/b"), Is.EqualTo(2));
    Assert.That(await RunAsync("blob", "restore", "media/b", "--version", version), Is.Zero, errors);
    Assert.That((await media.GetPropertiesAsync("b")).Size, Is.EqualTo(1234));
    Assert.That(await RunAsync("blob", "delete", "media/b", "--version", version), Is.EqualTo(2), "It is the current one.");
    Assert.That(errors, Does.Not.Contain("Parameter"));
    await media.UploadAsync("b", new byte[1]);
    Assert.That(await RunAsync("blob", "delete", "media/b", "--version", version), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "delete", "media/b", "--version", version), Is.EqualTo(1));
  }

  [Test]
  public async Task CopiesRenamesShowsAndDeletes()
  {
    await host.Storage.CreateContainerAsync("other");
    await media.UploadAsync("docs/a", "first"u8.ToArray(), new() { ContentType = "t/x", Metadata = new Dictionary<string, string> { ["k"] = "v" } });
    var first = (await media.GetPropertiesAsync("docs/a")).VersionTag;
    await media.UploadAsync("docs/a", "second"u8.ToArray());
    Assert.That(await RunAsync("blob", "show", "media/docs/a", "--version", first), Is.Zero, errors);
    Assert.That(output, Does.Contain("t/x").And.Contain("k=v").And.Contain(first).And.Contain("5 (5 bytes)"));
    Assert.That(await RunAsync("blob", "copy", "media/docs/a", "other/", "--version", first), Is.Zero, errors);
    Assert.That(await TextAsync("a", await host.Storage.GetContainerAsync("other")), Is.EqualTo("first"));
    Assert.That(await RunAsync("blob", "rename", "media/docs/a", "media/new/b"), Is.Zero, errors);
    Assert.That(await RunAsync("blob", "rename", "media/new/b", "other/b"), Is.EqualTo(2));
    Assert.That(await RunAsync("blob", "download", "media/new/b", Local("file")), Is.Zero, errors);
    Assert.That(File.ReadAllText(Local("file")), Is.EqualTo("second"));

    // One of these is not there. The other goes.
    Assert.That(await RunAsync("blob", "delete", "media/new/b", "media/none"), Is.EqualTo(1));
    Assert.That((output, errors), Is.EqualTo(("  ✓  Deleted 1 blob\n", "ztblobd blob: There is no blob 'media/none'.\n")));
    await media.UploadManyAsync(Enumerable.Range(0, 2500).Select(i => new BlobUploadContent($"many/{i}", new byte[1])));
    await media.UploadAsync("manyother", new byte[1]);
    Assert.That(await RunAsync("blob", "delete", "media/many/"), Is.EqualTo(2));
    Assert.That(await RunAsync("blob", "delete", "media/many", "--recursive"), Is.Zero, errors);
    Assert.That(output, Does.Contain("Deleted 2,500 blobs"));
    Assert.That(await NamesAsync(), Is.EqualTo(new[] { "manyother" }));
  }

  [Test]
  public async Task Containers()
  {
    Assert.That(await RunAsync("container", "create", "docs", "--versioning"), Is.Zero, errors);
    Assert.That(await RunAsync("container", "create", "a/b"), Is.EqualTo(2));
    Assert.That(await RunAsync("container", "list"), Is.Zero, errors);
    Assert.That(output, Is.EqualTo("docs\nmedia\n"));
    Write("a");
    Assert.That(await RunAsAsync("alice", "blob", "upload", Local("a"), "docs"), Is.EqualTo(1));
    Assert.That(await RunAsync("container", "grant", "docs", "alice", "read,write"), Is.Zero, errors);
    Assert.That(await RunAsync("container", "grant", "docs", "read", "--everyone"), Is.Zero, errors);
    Assert.That(await RunAsync("container", "grant", "docs", "alice"), Is.EqualTo(2));
    Assert.That(await RunAsync("container", "grant", "docs", "alice", "7"), Is.EqualTo(2));
    Assert.That(await RunAsAsync("alice", "blob", "upload", Local("a"), "docs"), Is.Zero, errors);
    Assert.That(await RunAsAsync("bob", "blob", "list", "docs"), Is.Zero, errors);
    Assert.That(await RunAsync("container", "show", "docs"), Is.Zero, errors);
    Assert.That(output, Does.Contain("alice: Read, Write").And.Contain("Versioning     yes"));
    Assert.That(await RunAsAsync("bob", "container", "show", "docs"), Is.Zero, errors);
    Assert.That(output, Does.Not.Contain("alice"));
    Assert.That(await RunAsync("container", "grant", "docs", "alice", "none"), Is.Zero, errors);
    Assert.That((await host.Storage.GetContainerPermissionsAsync("docs")).Principals.Keys, Is.EqualTo(new[] { "ops" }));

    Assert.That(await RunAsync("container", "delete", "docs"), Is.EqualTo(1));
    Assert.That(await RunAsync("container", "delete", "docs", "--recursive"), Is.Zero, errors);
    Assert.That(await RunAsync("container", "delete", "docs"), Is.EqualTo(1));
  }

  [Test]
  public async Task EncryptedContainersNeedTheirKey()
  {
    var (key, newKey) = (BlobEncryptionKey.Create("2026"), BlobEncryptionKey.Create("2027"));
    foreach (var (name, value) in new[] { ("key", key), ("new", newKey) })
      TestFiles.WritePrivate(Local(name), value.Export() + "\n");
    string[] keys = ["--key-file", Local("new"), "--key-file", Local("key"), "--name-key-file", Local("key")];
    Write("in/x/plain", "secret text");
    await media.WithEncryption(new BlobEncryptionOptions { Key = key, NameKey = key }).UploadAsync("old", "old text"u8.ToArray());
    Assert.That(await RunAsync(["blob", "upload", Local("in"), "media", .. keys]), Is.Zero, errors);
    Assert.That(await RunAsync(["blob", "download", "media", Local("out"), .. keys]), Is.Zero, errors);
    Assert.That(File.ReadAllText(Local("out/x/plain")) + File.ReadAllText(Local("out/old")), Is.EqualTo("secret textold text"));
    Assert.That(await RunAsync(["blob", "list", "media/x/", .. keys]), Is.Zero, errors);
    Assert.That(output, Does.Contain("x/plain"));
    Assert.That(await RunAsync(["blob", "rename", "media/x/plain", "media/y", .. keys]), Is.Zero, errors);
    Assert.That(await RunAsync(["blob", "show", "media/y", .. keys]), Is.Zero, errors);
    Assert.That(output, Does.Contain("11 (11 bytes)").And.Not.Contain("zonetree-encryption"));

    // Without the key, encrypted bytes do not pass for the contents, and no command makes a blob useless.
    var stored = (await NamesAsync())[0];
    Assert.That(await RunAsync("blob", "download", $"media/{stored}", Local("raw")), Is.EqualTo(1));
    Assert.That(errors, Does.Contain("--key-file"));
    Assert.That(await RunAsync("blob", "download", "media", Local("raw")), Is.EqualTo(1));
    Assert.That(Path.Exists(Local("raw")), Is.False);
    Assert.That(await RunAsync("blob", "rename", $"media/{stored}", "media/z"), Is.EqualTo(1));
    Assert.That(await RunAsync("blob", "copy", $"media/{stored}", "media/z"), Is.EqualTo(1));
    Assert.That(await RunAsync("blob", "show", $"media/{stored}"), Is.Zero, errors);
    Assert.That(output, Does.Contain("is encrypted").And.Not.Contain("zonetree-encryption"));
    Assert.That(await RunAsync("blob", "list", "media", "--name-key-file", Local("key")), Is.EqualTo(2));
  }

  [Test]
  public async Task MistakesAreRefusedBeforeAnythingHappens()
  {
    Write("one/same", "1");
    Write("two/same", "2");
    foreach (var (code, text) in new[]
    {
      (2, "blob frobnicate media"), (2, "blob list"), (2, "blob list media x"), (2, "blob list /media"), (2, "blob list media --metadata a=b"),
      (2, "blob list media --recursive=maybe"), (2, "blob list media --server x --data y"), (2, "blob upload @one/same media --metadata broken"),
      (2, "blob upload - media/folder/"), (2, "blob upload @one @two media"), (1, "blob upload @missing media"), (1, "blob upload @one/same none"),
      (2, "blob download media"), (2, "blob download media/x/ -"), (2, "blob show media/x/"), (2, "blob delete media"), (1, "blob show media/none"),
      (2, "container grant media alice wrong"), (1, "container show none"), (0, "blob --help"), (0, "blob"), (0, "container upload --help")
    })
      Assert.That(await RunAsync([.. text.Split(' ').Select(word => word.StartsWith('@') ? Local(word[1..]) : word)]), Is.EqualTo(code), $"{text}\n{errors}");
    Assert.That(await RunAsAsync("nobody", "blob", "list", "media"), Is.EqualTo(1));
    Assert.That(errors, Does.Contain("authentication"));
  }

  [Test]
  public async Task FindsAServerOnThisMachineByItsConfiguration()
  {
    var port = ((IPEndPoint)host.Server.LocalEndPoints[0]).Port;
    Write("site/ztblobd.json", $$"""{"Address":"127.0.0.1","Port":{{port}}}""");
    TestFiles.WritePrivate(Local("password"), "ops-secret-0123456789");
    Task<int> Run(Dictionary<string, string> environment, params string[] args) => Cli.RunAsync(["container", "list", .. args], environment.GetValueOrDefault, default);
    string[] login = ["--user", "ops", "--password-file", Local("password")];
    Assert.That(await Run([], ["--data", Local("site"), .. login]), Is.Zero);
    Assert.That(await Run([], ["--config", Local("site/ztblobd.json"), .. login]), Is.Zero);
    Assert.That(await Run(new() { ["ZTBLOBD_DATA_ROOT"] = Local("site"), ["ZTBLOBD_USER"] = "ops", ["ZTBLOBD_PASSWORD_FILE"] = Local("password") }), Is.Zero);
    Assert.That(await Run([], ["--server", $"127.0.0.1:{port}", "--anonymous"]), Is.EqualTo(1), "The server takes no anonymous clients.");
  }
}
