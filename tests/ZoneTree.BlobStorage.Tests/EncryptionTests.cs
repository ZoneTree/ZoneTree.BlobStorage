using System.Text;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class EncryptionTests
{
  const int Piece = 64 * 1024;
  const string Entry = "zonetree-encryption";
  static readonly BlobEncryptionKey Key = BlobEncryptionKey.Create("2026");
  static readonly BlobEncryptionKey NewKey = BlobEncryptionKey.Create("2027");
  string directory;
  TestServer host;
  // The container as the server and anyone without the key sees it, and the same one encrypted.
  IBlobContainer raw;
  EncryptedBlobContainer files;

  [SetUp]
  public async Task Start()
  {
    directory = Directory.CreateTempSubdirectory("encryption-").FullName;
    host = await TestServer.StartAsync(directory);
    raw = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    files = raw.WithEncryption(Key);
  }

  [TearDown]
  public async Task Stop()
  {
    await host.DisposeAsync();
    Directory.Delete(directory, recursive: true);
  }

  static byte[] Bytes(int length, int seed = 1)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static async Task<byte[]> ReadAsync(BlobDownload download)
  {
    await using (download)
    {
      using var memory = new MemoryStream();
      await download.Content.CopyToAsync(memory);
      Assert.That((download.Length, download.Content.Length, download.Content.Position), Is.EqualTo((memory.Length, memory.Length, memory.Length)));
      return memory.ToArray();
    }
  }

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name, long offset = 0, long? length = null, string version = null)
      => await ReadAsync(await container.DownloadAsync(name, new() { Offset = offset, Length = length, VersionTag = version }));

  static Dictionary<string, string> Note(string text) => new() { ["note"] = text };

  /// <summary>Puts a blob on the server as someone without the key can.</summary>
  Task PutRawAsync(string name, byte[] stored, IReadOnlyDictionary<string, string> metadata)
      => raw.UploadAsync(name, stored, new() { Metadata = metadata });

  [Test]
  public async Task EverySizeAndRangeReadsAsItWasWritten()
  {
    foreach (var size in new[] { 0, 1, Piece - 1, Piece, Piece + 1, 3 * Piece, 3 * Piece + 7, 5 * 1024 * 1024 })
    {
      var content = Bytes(size, size);
      var written = await files.UploadAsync("memory", content, new() { ContentType = "a/b", Metadata = Note("x") });
      var streamed = await files.UploadAsync("stream", new MemoryStream(content));
      Assert.That((written.Name, written.Size, written.ContentType, written.Metadata["note"]), Is.EqualTo(("memory", (long)size, "a/b", "x")));
      Assert.That((streamed.Name, streamed.Size, streamed.ContentType, streamed.Metadata.Count), Is.EqualTo(("stream", (long)size, (string)null, 0)));
      foreach (var name in new[] { "memory", "stream" })
      {
        Assert.That((await ReadAsync(files, name)).AsSpan().SequenceEqual(content), $"{name} {size}");
        Assert.That((await files.GetPropertiesAsync(name)).Size, Is.EqualTo(size));
        foreach (var offset in new[] { 0, 1, Piece - 1, Piece, Piece + 1, 2 * Piece, size / 2, size - 1, size }.Where(offset => offset >= 0 && offset <= size).Distinct())
        {
          foreach (var length in new long?[] { null, 0, 1, Piece, Piece + 1, size, long.MaxValue })
          {
            var expected = content.AsSpan(offset, (int)Math.Min(length ?? long.MaxValue, size - offset)).ToArray();
            await using var range = await files.DownloadAsync(name, new() { Offset = offset, Length = length });
            Assert.That((range.Offset, range.Length, range.Properties.Size), Is.EqualTo(((long)offset, (long)expected.Length, (long)size)));
            Assert.That((await ReadAsync(range)).AsSpan().SequenceEqual(expected), $"{name} {size} at {offset} for {length}");
          }
        }
        foreach (var offset in new[] { size + 1L, size + Piece, size + 10L * Piece, long.MaxValue })
          await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => files.DownloadAsync(name, new() { Offset = offset }));
      }
    }
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => files.DownloadAsync("memory", new() { Offset = -1 }));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => files.DownloadAsync("memory", new() { Length = -1 }));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.DownloadAsync("missing"));
  }

  [Test]
  public async Task TheServerGetsNothingReadable()
  {
    var secret = "a very secret text"u8.ToArray();
    await files.UploadAsync("small", secret, new() { ContentType = "secret/type", Metadata = Note("secret note") });
    await files.UploadAsync("large", Enumerable.Repeat(secret, 100_000).SelectMany(static bytes => bytes).ToArray());
    var stored = await raw.GetPropertiesAsync("small");
    Assert.That(stored.ContentType, Is.Null);
    Assert.That(stored.Metadata.Keys, Is.EqualTo(new[] { Entry }));
    Assert.That((await ReadAsync(raw, "small")).AsSpan().IndexOf("secret"u8), Is.EqualTo(-1));
    // Equal contents look different.
    await files.UploadAsync("again", secret);
    Assert.That(await ReadAsync(raw, "again"), Is.Not.EqualTo(await ReadAsync(raw, "small")));
    await host.StopAsync();
    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
    {
      var bytes = await File.ReadAllBytesAsync(file);
      Assert.That(bytes.AsSpan().IndexOf("secret"u8), Is.EqualTo(-1), file);
      Assert.That(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("secret")), Is.EqualTo(-1), file);
    }
  }

  [Test]
  public async Task SynchronousAndCancelledReadsLoseNothing()
  {
    var content = Bytes(20 * Piece + 5);
    await files.UploadAsync("blob", content);
    await using (var download = await files.DownloadAsync("blob"))
    {
      using var memory = new MemoryStream();
      download.Content.CopyTo(memory);
      Assert.That(memory.ToArray(), Is.EqualTo(content));
    }
    await using var other = await files.DownloadAsync("blob");
    var read = new byte[content.Length];
    var at = 0;
    while (at < read.Length)
    {
      await Assert.ThatAsync(async () => await other.Content.ReadAsync(read.AsMemory(at, 0), new CancellationToken(true)), Is.Zero);
      try { at += await other.Content.ReadAsync(read.AsMemory(at, Math.Min(50_000, read.Length - at)), new CancellationToken(at % 3 == 0)); }
      catch (OperationCanceledException) { at += await other.Content.ReadAsync(read.AsMemory(at, Math.Min(50_000, read.Length - at))); }
    }
    Assert.That(read, Is.EqualTo(content));
    await other.DisposeAsync();
    Assert.That(() => other.Content.Read(read, 0, 1), Throws.InstanceOf<ObjectDisposedException>());
  }

  [Test]
  public async Task ChangedContentsAreRefused()
  {
    var content = Bytes(3 * Piece + 100);
    await files.UploadAsync("blob", content);
    var (stored, metadata) = (await ReadAsync(raw, "blob"), (await raw.GetPropertiesAsync("blob")).Metadata);
    const int step = Piece + 28;
    byte[] Flip(int at)
    {
      var changed = (byte[])stored.Clone();
      changed[at] ^= 1;
      return changed;
    }
    var damaged = new Dictionary<string, byte[]>
    {
      ["nonce"] = Flip(0), ["bytes"] = Flip(step + 500), ["tag"] = Flip(step - 1), ["end"] = Flip(stored.Length - 1),
      ["cut at a piece"] = stored[..(2 * step)], ["cut in a piece"] = stored[..(2 * step + 1000)], ["cut to a rest"] = stored[..(step + 5)], ["empty"] = [],
      ["cut to nothing"] = stored[..28], ["longer"] = [.. stored, .. stored[..step]],
      ["swapped"] = [.. stored[step..(2 * step)], .. stored[..step], .. stored[(2 * step)..]],
      ["repeated"] = [.. stored[..step], .. stored[..step], .. stored[(2 * step)..]]
    };
    foreach (var (how, bytes) in damaged)
    {
      await PutRawAsync("blob", bytes, metadata);
      await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "blob"), how);
    }
    // A range reads only its own pieces, and what it gives is checked.
    await PutRawAsync("blob", damaged["tag"], metadata);
    Assert.That(await ReadAsync(files, "blob", step + 10, 50), Is.EqualTo(content.AsSpan(step + 10, 50).ToArray()));
    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "blob", 5, 5));
    // The end of a blob that was cut off is not its end.
    await PutRawAsync("blob", damaged["cut at a piece"], metadata);
    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "blob", 2 * Piece));
    await PutRawAsync("blob", stored, metadata);
    Assert.That(await ReadAsync(files, "blob"), Is.EqualTo(content));
  }

  [Test]
  public async Task ABlobOpensOnlyInItsPlaceAndWithItsKey()
  {
    await files.UploadAsync("one", Bytes(100), new() { Metadata = Note("one") });
    var (stored, metadata) = (await ReadAsync(raw, "one"), (await raw.GetPropertiesAsync("one")).Metadata);
    // The server passes it off as another blob, or as one of another container.
    await raw.CopyAsync("one", "two");
    await raw.RenameAsync("two", "three");
    var others = await host.Storage.CreateContainerAsync("others");
    await others.UploadAsync("one", stored, new() { Metadata = metadata });
    await Assert.ThrowsAsync<BlobDecryptionException>(() => files.GetPropertiesAsync("three"));
    await Assert.ThrowsAsync<BlobDecryptionException>(() => ReadAsync(files, "three"));
    await Assert.ThrowsAsync<BlobDecryptionException>(() => ReadAsync(others.WithEncryption(Key), "one"));
    // Another key, and one with the same name.
    var missing = await Assert.ThrowsAsync<BlobDecryptionException>(() => ReadAsync(raw.WithEncryption(NewKey), "one"));
    Assert.That(missing.Message, Does.Contain("'2026'"));
    await Assert.ThrowsAsync<BlobDecryptionException>(() => ReadAsync(raw.WithEncryption(BlobEncryptionKey.Create("2026")), "one"));
    foreach (var seal in new[] { "", "1:", "1:2026:", "1:2026:AAAA", "1:2026:***", "2" + metadata[Entry][1..], metadata[Entry][..^1] + (metadata[Entry][^1] == 'A' ? 'B' : 'A'), metadata[Entry][..^8] })
    {
      await PutRawAsync("one", stored, new Dictionary<string, string> { [Entry] = seal });
      await Assert.ThrowsAsync<BlobDecryptionException>(() => ReadAsync(files, "one"), seal);
    }
    Assert.That(() => files.WithEncryption(Key), Throws.ArgumentException);
    Assert.That(() => files.AppendAsync("log", Bytes(1)), Throws.InstanceOf<NotSupportedException>());
  }

  [Test]
  public async Task BlobsThatAreNotEncryptedReadAsTheyAre()
  {
    foreach (var size in new[] { 0, 1, Piece, Piece + 1, 3 * Piece + 7, 40 * Piece + 3 })
    {
      var content = Bytes(size, size);
      await raw.UploadAsync("plain", content, new() { ContentType = "a/b", Metadata = Note("x") });
      // A new container knows nothing of the blob, and the second read of a range does.
      foreach (var offset in new[] { 0, 1, Piece - 1, Piece, Piece + 1, 2 * Piece, 40 * Piece, 40 * Piece + 2, size - 1, size }.Where(offset => offset >= 0 && offset <= size).Distinct())
        foreach (var length in new long?[] { null, 0, 1, 100, Piece, Piece + 1, long.MaxValue })
        {
          var fresh = raw.WithEncryption(Key);
          var expected = content.AsMemory(offset, (int)Math.Min(length ?? size, size - offset));
          for (var turn = 0; turn < 2; ++turn)
          {
            await using var download = await fresh.DownloadAsync("plain", new() { Offset = offset, Length = length });
            Assert.That((download.Offset, download.Properties.Name, download.Properties.Size, download.Properties.ContentType), Is.EqualTo(((long)offset, "plain", (long)size, "a/b")));
            Assert.That((await ReadAsync(download)).AsSpan().SequenceEqual(expected.Span), $"{size} {offset} {length}");
          }
        }
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(raw.WithEncryption(Key), "plain", size + 1));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(files, "plain", size + 1));
    }

    // Copies and renames leave it as it is.
    var bytes = await ReadAsync(raw, "plain");
    await files.CopyAsync("plain", "copy");
    var changed = await files.CopyAsync("plain", "changed", new() { ContentType = "c/d", Metadata = Note("y") });
    var renamed = await files.RenameAsync("copy", "renamed");
    Assert.That((changed.ContentType, changed.Metadata["note"], renamed.Name, renamed.ContentType, renamed.Metadata["note"]), Is.EqualTo(("c/d", "y", "renamed", "a/b", "x")));
    Assert.That((await ReadAsync(raw, "renamed")).AsSpan().SequenceEqual(bytes));
    Assert.That((await files.GetPropertiesAsync("renamed")).Size, Is.EqualTo(bytes.Length));
    var stage = await raw.StageAsync(Bytes(Piece + 9));
    Assert.That((await ReadAsync(await files.DownloadAsync(stage.Reference, new() { Offset = Piece }))).AsSpan().SequenceEqual(Bytes(Piece + 9).AsSpan(Piece)));

    // Both kinds are read together, and a new key passes over these.
    await files.UploadAsync("secret", Bytes(50));
    var found = new Dictionary<string, byte[]>();
    await foreach (var (name, download) in files.DownloadManyAsync(["renamed", "secret", "none"]))
      found[name] = download == null ? null : await ReadAsync(download);
    Assert.That(found["renamed"].AsSpan().SequenceEqual(bytes) && found["secret"].AsSpan().SequenceEqual(Bytes(50)) && found["none"] == null);
    Assert.That(await raw.WithEncryption(new BlobEncryptionOptions { Key = NewKey, OlderKeys = [Key] }).ChangeKeyAsync(), Is.EqualTo(1));

    // A blob can change from one kind to the other between reads, and an upload always encrypts.
    await files.UploadAsync("plain", bytes);
    Assert.That((await raw.GetPropertiesAsync("plain")).Metadata, Does.ContainKey(Entry));
    Assert.That((await ReadAsync(files, "plain", 2 * Piece + 5, 100)).AsSpan().SequenceEqual(bytes.AsSpan(2 * Piece + 5, 100)));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(files, "plain", bytes.Length + 1));
    var upload = await files.BeginUploadAsync("plain");
    await upload.UploadPartAsync(1, bytes);
    await upload.UploadPartAsync(2, bytes);
    await upload.CompleteAsync();
    Assert.That((await ReadAsync(files, "plain", bytes.Length + 5, 100)).AsSpan().SequenceEqual(bytes.AsSpan(5, 100)));
    await raw.UploadAsync("plain", bytes);
    Assert.That((await ReadAsync(files, "plain", bytes.Length - 5)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - 5)));
  }

  [Test]
  public async Task PartsReadAsOneBlob([Values] bool encryptNames)
  {
    files = raw.WithEncryption(new BlobEncryptionOptions { Key = Key, NameKey = encryptNames ? Key : null });
    var parts = new Dictionary<int, byte[]>
    {
      [2] = Bytes(Piece, 2), [3] = [], [5] = Bytes(5 * 1024 * 1024 + 3, 5), [7] = Bytes(10, 7), [BlobLimits.MaximumParts] = Bytes(2 * Piece + 1, 9)
    };
    var upload = await files.BeginUploadAsync("folder/blob", new() { ContentType = "a/b", Metadata = Note("parts") });
    await upload.UploadPartAsync(5, "replaced"u8.ToArray());
    await Task.WhenAll(parts.Select(part => part.Key % 2 == 0 ? upload.UploadPartAsync(part.Key, part.Value) : upload.UploadPartAsync(part.Key, new MemoryStream(part.Value))));
    await upload.UploadPartAsync(4, "left out"u8.ToArray());
    Assert.That(await files.EnumerateUploadsAsync("folder/").Select(item => (item.Id, item.Name)).ToArrayAsync(), Is.EqualTo(new[] { (upload.Id, "folder/blob") }));

    // Another client goes on with it, and a newer key closes it.
    upload = await raw.WithEncryption(new BlobEncryptionOptions { Key = NewKey, OlderKeys = [Key], NameKey = encryptNames ? Key : null }).ResumeUploadAsync(upload.Id);
    Assert.That((upload.Name, (await upload.GetPartsAsync()).Where(part => part.Number != 4).Select(part => (part.Number, part.Size)).ToArray()),
        Is.EqualTo(("folder/blob", parts.Select(part => (part.Key, (long)part.Value.Length)).ToArray())));
    await Assert.ThrowsAsync<ArgumentException>(() => upload.CompleteAsync([2, 6]));
    await Assert.ThrowsAsync<ArgumentException>(() => upload.CompleteAsync([3, 2]));
    await Assert.ThrowsAsync<ArgumentException>(() => upload.CompleteAsync([0, 2]));
    var content = parts.Values.SelectMany(static bytes => bytes).ToArray();
    var blob = await upload.CompleteAsync([.. parts.Keys]);
    Assert.That((blob.Name, blob.Size, blob.ContentType, blob.Metadata["note"]), Is.EqualTo(("folder/blob", (long)content.Length, "a/b", "parts")));

    files = raw.WithEncryption(new BlobEncryptionOptions { Key = NewKey, NameKey = encryptNames ? Key : null });
    Assert.That((await files.GetPropertiesAsync("folder/blob")).Size, Is.EqualTo(content.Length));
    foreach (var offset in new[] { 0, 1, Piece - 1, Piece, Piece + 1, 5 * 1024 * 1024 + Piece + 2, content.Length - 2 * Piece - 1, content.Length - 1, content.Length })
    {
      foreach (var length in new long?[] { null, 0, 1, Piece + 5, 5 * 1024 * 1024 + 20 })
        Assert.That((await ReadAsync(files, "folder/blob", offset, length)).AsSpan()
            .SequenceEqual(content.AsSpan(offset, (int)Math.Min(length ?? int.MaxValue, content.Length - offset))), $"{offset} for {length}");
    }
    Assert.That(await ReadAsync(await files.DownloadManyAsync(["folder/blob"]).Select(item => item.Download).SingleAsync()), Is.EqualTo(content));

    // What this client knows of the parts is of no use once the blob is another one.
    foreach (var other in new[] { Bytes(10), Bytes(9 * 1024 * 1024) })
    {
      await ReadAsync(files, "folder/blob", 5, 1);
      await files.CopyAsync("folder/blob", "kept");
      await files.UploadAsync("folder/blob", other);
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => files.DownloadAsync("folder/blob", new() { Offset = other.Length + 1 }));
      Assert.That(await ReadAsync(files, "folder/blob", 5), Is.EqualTo(other[5..]));
      await files.CopyAsync("kept", "folder/blob");
      Assert.That(await ReadAsync(files, "folder/blob", 5 * 1024 * 1024 + Piece), Is.EqualTo(content[(5 * 1024 * 1024 + Piece)..]));
    }
  }

  [Test]
  public async Task AMissingPartIsNoticed()
  {
    var upload = await files.BeginUploadAsync("blob");
    foreach (var number in new[] { 1, 2, 3 })
      await upload.UploadPartAsync(number, Bytes(1000, number));
    // Someone without the key completes it. No digest says which parts belong to it.
    await (await raw.ResumeUploadAsync(upload.Id)).CompleteAsync([1, 3]);
    await Assert.ThrowsAsync<BlobCorruptionException>(() => files.GetPropertiesAsync("blob"));
    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "blob"));

    upload = await files.BeginUploadAsync("blob");
    foreach (var number in new[] { 1, 2, 3 })
      await upload.UploadPartAsync(number, Bytes(1000, number));
    await upload.CompleteAsync();
    Assert.That((await ReadAsync(files, "blob")).Length, Is.EqualTo(3000));
    // The server drops the second part, and keeps the seal.
    var metadata = (await raw.GetPropertiesAsync("blob")).Metadata;
    var stored = await ReadAsync(raw, "blob");
    var forged = await raw.BeginUploadAsync("blob", new() { Metadata = metadata });
    await forged.UploadPartAsync(1, stored[..1028]);
    await forged.UploadPartAsync(3, stored[^1028..]);
    await forged.CompleteAsync();
    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "blob"));
    await PutRawAsync("blob", stored, metadata);
    await Assert.ThrowsAsync<BlobCorruptionException>(() => ReadAsync(files, "blob"));
    // Neither kind of upload passes for the other one, and a plain one is not encrypted.
    await Assert.ThrowsAsync<BlobDecryptionException>(async () => await files.ResumeUploadAsync((await raw.BeginUploadAsync("plain")).Id));
    await Assert.ThrowsAsync<ArgumentException>(async () => await (await files.BeginUploadAsync("none")).CompleteAsync());
    upload = await files.BeginUploadAsync("gone");
    await upload.AbortAsync();
    await Assert.ThrowsAsync<BlobUploadNotFoundException>(() => files.ResumeUploadAsync(upload.Id));
  }

  [Test]
  public async Task CopiesAndRenamesKeepTheirContents([Values] bool encryptNames)
  {
    var options = new BlobEncryptionOptions { Key = Key, NameKey = encryptNames ? NewKey : null };
    files = raw.WithEncryption(options);
    var other = (await host.Storage.CreateContainerAsync("others")).WithEncryption(options);
    var content = Bytes(300_000);
    var first = await files.UploadAsync("a/one", content, new() { ContentType = "a/b", Metadata = Note("one") });
    var copy = await files.CopyAsync("a/one", "a/two");
    Assert.That((copy.Name, copy.Size, copy.ContentType, copy.Metadata["note"]), Is.EqualTo(("a/two", 300_000L, "a/b", "one")));
    copy = await other.CopyAsync("a/one", "three", new() { SourceContainer = "files", ContentType = "c/d", Metadata = Note("three") });
    Assert.That((copy.Container, copy.ContentType, copy.Metadata["note"]), Is.EqualTo(("others", "c/d", "three")));
    Assert.That(await ReadAsync(other, "three"), Is.EqualTo(content));

    var renamed = await files.RenameAsync("a/two", "b/two", destinationConditions: BlobConditions.CreateOnly);
    Assert.That((renamed.Name, renamed.ContentType, renamed.Metadata["note"], renamed.Size), Is.EqualTo(("b/two", "a/b", "one", 300_000L)));
    Assert.That((await files.GetPropertiesAsync("b/two")).VersionTag, Is.EqualTo(renamed.VersionTag));
    Assert.That(await ReadAsync(files, "b/two"), Is.EqualTo(content));
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.RenameAsync("a/two", "c"));
    await Assert.ThrowsAsync<ArgumentException>(() => files.RenameAsync("b/two", "b/two"));

    // The conditions of the caller hold as they do elsewhere.
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.RenameAsync("b/two", "a/one", destinationConditions: BlobConditions.CreateOnly));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.RenameAsync("b/two", "c", BlobConditions.IfVersion(first.VersionTag)));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.CopyAsync("a/one", "b/two", new() { Conditions = BlobConditions.CreateOnly }));
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.CopyAsync("a/one", "c", new() { SourceConditions = new(IfNoneMatch: first.VersionTag) }));
    await files.RenameAsync("b/two", "c", BlobConditions.IfVersion(renamed.VersionTag));

    // History, and a copy of an earlier version.
    await files.UploadAsync("a/one", "second"u8.ToArray(), new() { Conditions = BlobConditions.IfVersion(first.VersionTag) });
    await Assert.ThrowsAsync<BlobConditionFailedException>(() => files.UploadAsync("a/one", "third"u8.ToArray(), new() { Conditions = BlobConditions.CreateOnly }));
    Assert.That(await ReadAsync(files, "a/one", version: first.VersionTag), Is.EqualTo(content));
    Assert.That((await files.GetPropertiesAsync("a/one", first.VersionTag)).Metadata["note"], Is.EqualTo("one"));
    await files.CopyAsync("a/one", "old", new() { SourceVersionTag = first.VersionTag });
    Assert.That(await ReadAsync(files, "old"), Is.EqualTo(content));
    Assert.That((await files.RestoreVersionAsync("a/one", first.VersionTag)).Size, Is.EqualTo(300_000));
    Assert.That(await ReadAsync(files, "a/one"), Is.EqualTo(content));
    var versions = await files.EnumerateVersionsAsync("a/").Select(item => item.Name).ToArrayAsync();
    Assert.That(versions.Distinct(), Is.EquivalentTo(new[] { "a/one", "a/two" }));
    var earlier = await files.EnumerateVersionsAsync("a/").FirstAsync(item => item is { Name: "a/one", IsCurrent: false });
    Assert.That(await files.DeleteVersionAsync("a/one", earlier.VersionTag), Is.True);
    Assert.That(await files.DeleteAsync("a/one"), Is.True);
    Assert.That(await files.DeleteAsync("a/one"), Is.False);
  }

  [Test]
  public async Task ACopyFollowsABlobThatChanges()
  {
    await files.UploadAsync("busy", Bytes(10));
    using var stop = new CancellationTokenSource();
    var writer = Task.Run(async () =>
    {
      for (var i = 0; !stop.IsCancellationRequested; ++i)
        await files.UploadAsync("busy", Bytes(1000 + i % 10, i), new() { Metadata = Note((1000 + i % 10).ToString()) });
    });
    for (var i = 0; i < 100; ++i)
    {
      await files.CopyAsync("busy", "copy");
      await using var download = await files.DownloadAsync("copy");
      Assert.That((await ReadAsync(download)).Length, Is.EqualTo(download.Properties.Size));
      Assert.That(download.Properties.Metadata.GetValueOrDefault("note", "10"), Is.EqualTo(download.Properties.Size.ToString()));
    }
    await stop.CancelAsync();
    await writer;
  }

  [Test]
  public async Task Batches([Values] bool encryptNames)
  {
    files = raw.WithEncryption(new BlobEncryptionOptions { Key = Key, NameKey = encryptNames ? Key : null });
    var blobs = Enumerable.Range(0, 1000).Select(i => new BlobUploadContent($"many/{i}", Bytes(i % 200 == 0 ? 256 * 1024 - 4 * 28 - 1 + i / 200 : i, i),
        new() { ContentType = $"type/{i}", Metadata = Note(i.ToString()) })).Append(new("many/large", Bytes(5 * 1024 * 1024))).ToArray();
    var stored = await files.UploadManyAsync(blobs);
    Assert.That(stored.Select(blob => (blob.Name, blob.Size, blob.ContentType)), Is.EqualTo(blobs.Select(blob => (blob.Name, (long)blob.Content.Length, blob.Options?.ContentType))));
    var next = 0;
    await foreach (var (name, download) in files.DownloadManyAsync(blobs.Select(blob => blob.Name).Append("missing").Append(new string('x', 2000))))
    {
      if (next >= blobs.Length)
      {
        Assert.That(download, Is.Null);
        ++next;
        continue;
      }
      Assert.That((name, download.Properties.Name, download.Properties.ContentType), Is.EqualTo((blobs[next].Name, name, blobs[next].Options?.ContentType)));
      Assert.That(await ReadAsync(download), Is.EqualTo(blobs[next++].Content.ToArray()), name);
    }
    Assert.That(next, Is.EqualTo(blobs.Length + 2));

    // One that is refused keeps its own name and error.
    var refused = await Assert.ThrowsAsync<BlobUploadManyException>(() => files.UploadManyAsync([
        new("good/1", Bytes(5)), new("", Bytes(5)), new("many/1", Bytes(5), new() { Conditions = BlobConditions.CreateOnly }),
        new("long", Bytes(5), new() { Metadata = Note(new string('m', 7000)) }), new("good/2", Bytes(300_000))]));
    Assert.That(refused.Results.Select(result => (result.Name, result.Error?.GetType())), Is.EqualTo(new[]
    {
      ("good/1", null), ("", typeof(ArgumentException)), ("many/1", typeof(BlobConditionFailedException)), ("long", typeof(ArgumentException)), ("good/2", null)
    }));
    Assert.That(refused.Results[4].Properties.Size, Is.EqualTo(300_000));

    var kept = await Assert.ThrowsAsync<BlobDeleteManyException>(() => files.DeleteManyAsync([new BlobDeletion("good/1"), new("good/2", BlobConditions.IfVersion("other")), new("missing")]));
    Assert.That(kept.Results.Select(result => (result.Name, result.Deleted, result.Error == null)),
        Is.EqualTo(new[] { ("good/1", true, true), ("good/2", false, false), ("missing", false, true) }));
    Assert.That(await files.DeleteManyAsync(blobs.Select(blob => blob.Name)), Is.All.True);
    Assert.That(await files.EnumerateAsync().Select(item => item.Name).ToArrayAsync(), Is.EqualTo(new[] { "good/2" }));
  }

  [Test]
  public async Task StagedBlobs()
  {
    var content = Bytes(6 * 1024 * 1024);
    foreach (var stage in new[] { await files.StageAsync(content, new() { Metadata = Note("s") }), await files.StageAsync(new MemoryStream(content), new() { Metadata = Note("s") }) })
    {
      Assert.That((stage.Properties.Size, stage.Properties.Metadata["note"]), Is.EqualTo(((long)content.Length, "s")));
      Assert.That((await files.GetPropertiesAsync(stage.Reference)).Size, Is.EqualTo(content.Length));
      Assert.That(await ReadAsync(await files.DownloadAsync(stage.Reference)), Is.EqualTo(content));
      Assert.That(await ReadAsync(await files.DownloadAsync(stage.Reference, new() { Offset = 70_000, Length = 100 })), Is.EqualTo(content.AsSpan(70_000, 100).ToArray()));
      await Assert.ThrowsAsync<BlobDecryptionException>(() => raw.WithEncryption(NewKey).DownloadAsync(stage.Reference));
    }
    Assert.That(() => files.StageAsync(content, new() { Conditions = BlobConditions.CreateOnly }), Throws.ArgumentException);
  }

  [Test]
  public async Task NamesAreHiddenAndFoldersWork()
  {
    var options = new BlobEncryptionOptions { Key = Key, NameKey = Key };
    files = raw.WithEncryption(options);
    string[] all = ["customers/acme/report.pdf", "customers/acme/notes", "customers/zeta/report.pdf", "report.pdf", "customers//double", "customers/", "übung/ß 日本"];
    foreach (var name in all)
      await files.UploadAsync(name, Encoding.UTF8.GetBytes(name));
    var stored = await raw.EnumerateAsync().Select(item => item.Name).ToArrayAsync();
    Assert.That(stored, Has.Length.EqualTo(all.Length).And.All.Matches<string>(name => name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/')));
    // The same part looks different in each folder, and each container.
    Assert.That(stored.Select(name => name.Split('/')[^1]).Where(part => part.Length != 0).Distinct().Count(), Is.EqualTo(all.Length - 1));
    var others = (await host.Storage.CreateContainerAsync("others")).WithEncryption(options);
    await others.UploadAsync("report.pdf", Bytes(1));
    Assert.That(stored, Has.None.EqualTo((await host.Storage.GetContainerAsync("others").Result.EnumerateAsync().SingleAsync()).Name));

    Assert.That(await files.EnumerateAsync().Select(item => item.Name).ToArrayAsync(), Is.EquivalentTo(all));
    foreach (var name in all)
      Assert.That(await ReadAsync(files, name), Is.EqualTo(Encoding.UTF8.GetBytes(name)));
    var names = new List<string>();
    var folders = new List<string>();
    string token = null;
    do
    {
      var page = await files.ListAsync(new() { Prefix = "customers/", Delimiter = "/", PageSize = 1, ContinuationToken = token });
      names.AddRange(page.Blobs.Select(blob => blob.Name));
      folders.AddRange(page.Prefixes);
      token = page.ContinuationToken;
    }
    while (token != null);
    Assert.That((names.ToArray(), folders.Order(StringComparer.Ordinal).ToArray()), Is.EqualTo((new[] { "customers/" }, new[] { "customers//", "customers/acme/", "customers/zeta/" })));
    await Assert.ThrowsAsync<ArgumentException>(() => files.ListAsync(new() { Prefix = "cust" }));
    await Assert.ThrowsAsync<ArgumentException>(() => files.ListAsync(new() { Delimiter = "-" }));

    // A name can be as long as its encrypted form still fits.
    await files.UploadAsync(new string('n', 752), Bytes(1));
    Assert.That((await Assert.ThrowsAsync<ArgumentException>(() => files.UploadAsync(new string('n', 753), Bytes(1)))).Message, Does.Contain("1024"));
    // Another name key finds nothing, and says so when it lists.
    var wrong = raw.WithEncryption(new BlobEncryptionOptions { Key = Key, NameKey = NewKey });
    await Assert.ThrowsAsync<BlobNotFoundException>(() => wrong.GetPropertiesAsync("report.pdf"));
    await Assert.ThrowsAsync<BlobDecryptionException>(async () => await wrong.EnumerateAsync().ToArrayAsync());
    await raw.UploadAsync("plain", Bytes(1));
    await Assert.ThrowsAsync<BlobDecryptionException>(async () => await files.EnumerateAsync().ToArrayAsync());
  }

  [Test]
  public async Task AnotherKeyTakesOverWithoutNewContents([Values] bool encryptNames)
  {
    var names = encryptNames ? Key : null;
    files = raw.WithEncryption(new BlobEncryptionOptions { Key = Key, NameKey = names });
    var content = Bytes(300_000);
    var first = await files.UploadAsync("a/blob", content, new() { ContentType = "a/b", Metadata = Note("first") });
    await files.UploadAsync("a/blob", Bytes(10));
    await files.UploadManyAsync(Enumerable.Range(0, 100).Select(i => new BlobUploadContent($"many/{i}", Bytes(i, i))));
    var upload = await files.BeginUploadAsync("parts");
    await upload.UploadPartAsync(1, content);
    await upload.UploadPartAsync(2, content);
    await upload.CompleteAsync();
    await files.UploadAsync("deleted", Bytes(5));
    await files.DeleteAsync("deleted");
    var before = await raw.EnumerateVersionsAsync().ToArrayAsync();

    var changing = raw.WithEncryption(new BlobEncryptionOptions { Key = NewKey, OlderKeys = [Key], NameKey = names });
    await changing.UploadAsync("new", Bytes(7));
    Assert.That(await ReadAsync(changing, "a/blob", version: first.VersionTag), Is.EqualTo(content));
    Assert.That(await changing.ChangeKeyAsync(), Is.EqualTo(104));
    Assert.That(await changing.ChangeKeyAsync(), Is.Zero);
    // The versions, their tags and their times are the same.
    Assert.That((await raw.EnumerateVersionsAsync().ToArrayAsync()).Where(item => before.Contains(item)), Is.EquivalentTo(before));

    await host.RestartAsync();
    raw = await host.Storage.GetContainerAsync("files");
    var changed = raw.WithEncryption(new BlobEncryptionOptions { Key = NewKey, NameKey = names });
    var earlier = await changed.GetPropertiesAsync("a/blob", first.VersionTag);
    Assert.That((earlier.ContentType, earlier.Metadata["note"], earlier.Size, earlier.LastModified), Is.EqualTo(("a/b", "first", 300_000L, first.LastModified)));
    Assert.That(await ReadAsync(changed, "a/blob", version: first.VersionTag), Is.EqualTo(content));
    Assert.That(await ReadAsync(changed, "many/99"), Is.EqualTo(Bytes(99, 99)));
    Assert.That(await ReadAsync(changed, "parts"), Is.EqualTo(content.Concat(content).ToArray()));
    await Assert.ThrowsAsync<BlobDecryptionException>(() => ReadAsync(raw.WithEncryption(new BlobEncryptionOptions { Key = Key, NameKey = names }), "a/blob"));

    // One that cannot be opened is reported after the others were changed.
    await raw.WithEncryption(new BlobEncryptionOptions { Key = BlobEncryptionKey.Create("lost"), NameKey = names }).UploadAsync("lost", Bytes(5));
    var third = BlobEncryptionKey.Create("2028");
    var last = raw.WithEncryption(new BlobEncryptionOptions { Key = third, OlderKeys = [NewKey], NameKey = names });
    Assert.That((await Assert.ThrowsAsync<BlobDecryptionException>(() => last.ChangeKeyAsync())).Message, Does.Contain("'lost'"));
    Assert.That(await ReadAsync(raw.WithEncryption(new BlobEncryptionOptions { Key = third, NameKey = names }), "many/99"), Is.EqualTo(Bytes(99, 99)));
  }

  [Test]
  public async Task ABackupRestoresWithTheKeyAlone()
  {
    var target = Directory.CreateTempSubdirectory("encryption-backup-").FullName;
    try
    {
      await using var source = await TestServer.StartAsync(Path.Combine(target, "source"), backup: new() { Location = BlobBackupLocation.InDirectory(Path.Combine(target, "backups")) });
      var options = new BlobEncryptionOptions { Key = NewKey, OlderKeys = [Key], NameKey = Key };
      var container = await source.Storage.CreateContainerAsync("files");
      await container.WithEncryption(new BlobEncryptionOptions { Key = Key, NameKey = Key }).UploadAsync("a/blob", Bytes(300_000));
      await source.Storage.Backups.CreateAsync();
      await container.WithEncryption(options).ChangeKeyAsync();
      // The changed seals are in the next backup, and the contents are not sent again.
      Assert.That((await source.Storage.Backups.CreateAsync()).SentBytes, Is.LessThan(100_000));
      await BlobBackupLocation.InDirectory(Path.Combine(target, "backups")).RestoreAsync(null, Path.Combine(target, "restored"));
      await using var restored = await TestServer.StartAsync(Path.Combine(target, "restored"));
      Assert.That(await ReadAsync((await restored.Storage.GetContainerAsync("files")).WithEncryption(new BlobEncryptionOptions { Key = NewKey, NameKey = Key }), "a/blob"),
          Is.EqualTo(Bytes(300_000)));
    }
    finally { Directory.Delete(target, recursive: true); }
  }

  [Test]
  public async Task AWriterThatCannotReadStillEncrypts()
  {
    await host.Storage.SetContainerPermissionsAsync("files", new() { Principals = new Dictionary<string, BlobPermissions> { ["bob"] = BlobPermissions.Write } });
    await using var bob = await host.ConnectAsAsync("bob", "bob-secret-0123456789");
    var writer = (await bob.GetContainerAsync("files")).WithEncryption(Key);
    await writer.UploadAsync("from bob", Bytes(100));
    var upload = await writer.BeginUploadAsync("parts");
    await upload.UploadPartAsync(1, Bytes(100));
    await upload.CompleteAsync();
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ReadAsync(writer, "from bob"));
    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.RenameAsync("from bob", "other"));
    Assert.That(await ReadAsync(files, "parts"), Is.EqualTo(Bytes(100)));
  }

  [Test]
  public void KeysAreTextAndCheckTheirRules()
  {
    var again = BlobEncryptionKey.Parse(Key.Export() + "\n");
    Assert.That((again.Name, again.Export(), again.ToString()), Is.EqualTo((Key.Name, Key.Export(), "2026")));
    Assert.That(Convert.FromBase64String(Key.Export()["2026:".Length..]), Has.Length.EqualTo(BlobEncryptionKey.Size));
    foreach (var text in new[] { "", "2026", "2026:", ":" + Key.Export()[5..], "2026:AAAA", Key.Export() + "AAAA", "a b" + Key.Export()[4..] })
      Assert.That(() => BlobEncryptionKey.Parse(text), Throws.InstanceOf<FormatException>(), text);
    Assert.That(() => BlobEncryptionKey.Create("a:b"), Throws.ArgumentException);
    Assert.That(() => new BlobEncryptionKey("a", new byte[31]), Throws.ArgumentException);
    Assert.That(() => raw.WithEncryption(new BlobEncryptionOptions { Key = Key, OlderKeys = [BlobEncryptionKey.Create("2026")] }), Throws.ArgumentException.With.Message.Contains("2026"));
    Assert.That(() => raw.WithEncryption(new BlobEncryptionOptions { Key = Key, OlderKeys = [Key] }), Throws.Nothing);
  }
}
