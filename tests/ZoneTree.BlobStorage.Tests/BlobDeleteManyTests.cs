using System.Reflection;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class BlobDeleteManyTests
{
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("delete-many-");

  [TearDown]
  public void Delete() => root.Delete(true);

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static async Task<byte[]> ReadAsync(IBlobContainer container, string name)
  {
    await using var download = await container.DownloadAsync(name);
    using var memory = new MemoryStream();
    await download.Content.CopyToAsync(memory);
    return memory.ToArray();
  }

  static async Task<string[]> NamesAsync(IBlobContainer container)
  {
    var names = new List<string>();
    await foreach (var item in container.EnumerateAsync())
      names.Add(item.Name);
    return [.. names];
  }

  static int BudgetOf(ZoneTreeBlobClient client)
      => ((SemaphoreSlim)typeof(ZoneTreeBlobClient).GetProperty("BatchesAhead", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(client)).CurrentCount;

  [TestCase(SynchronousMode.Normal)]
  [TestCase(SynchronousMode.Full)]
  public async Task BlobsOfEveryKindGoAndTheOthersStay(SynchronousMode mode)
  {
    await using var host = await TestServer.StartAsync(root.FullName, new()
    {
      Synchronous = mode, CompactionInterval = TimeSpan.FromHours(1), DownloadLease = TestServer.TestLease
    });
    var files = await host.Storage.CreateContainerAsync("files");
    // Several batches: blobs in their records, in volumes, of parts and of appends.
    var blobs = Enumerable.Range(0, 5000).Select(i => new BlobUploadContent($"{i:D4}", Bytes(i % 10 == 0 ? 10_000 : i % 50, i))).ToArray();
    await files.UploadManyAsync(blobs);
    await files.UploadAsync("parts", Bytes(5_000_000, 1));
    await files.AppendAsync("log", Bytes(100, 1));
    await files.AppendAsync("log", Bytes(100, 2));

    // Every third name is not there.
    var names = blobs.Take(4000).SelectMany((blob, i) => i % 2 == 0 ? new[] { blob.Name, $"missing/{blob.Name}" } : [blob.Name])
        .Append("parts").Append("log").ToArray();
    var deleted = await files.DeleteManyAsync(names);
    Assert.That(deleted, Is.EqualTo(names.Select(name => !name.StartsWith("missing"))));
    await VerifyAsync();
    Assert.That((await files.GetStatisticsAsync()).Deletes, Is.EqualTo(4002));
    // Nothing is left to delete, or to use the volumes.
    Assert.That(await files.DeleteManyAsync(names), Has.All.False);
    await host.RestartAsync();
    files = await host.Storage.GetContainerAsync("files");
    await VerifyAsync();

    async Task VerifyAsync()
    {
      var left = blobs[4000..];
      Assert.That(await NamesAsync(files), Is.EqualTo(left.Select(blob => blob.Name)));
      Assert.That(await ReadAsync(files, "4990"), Is.EqualTo(Bytes(10_000, 4990)));
      var statistics = await files.GetStatisticsAsync();
      Assert.That((statistics.Blobs, statistics.Bytes, statistics.Versions), Is.EqualTo((1000L, left.Sum(blob => (long)blob.Content.Length), 0L)));
    }
  }

  [Test]
  public async Task DeletedBlobsKeepTheirVersions()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    var blobs = Enumerable.Range(0, 200).Select(i => new BlobUploadContent($"{i:D3}", Bytes(i % 2 == 0 ? 10 : 10_000, i))).ToArray();
    var stored = await files.UploadManyAsync(blobs);
    Assert.That(await files.DeleteManyAsync(blobs.Select(blob => blob.Name)), Has.All.True);
    Assert.That(await NamesAsync(files), Is.Empty);
    var versions = new List<BlobVersionItem>();
    await foreach (var version in files.EnumerateVersionsAsync())
      versions.Add(version);
    Assert.That(versions.Select(version => (version.Name, version.IsDeleteMarker)), Is.EqualTo(blobs.SelectMany(blob => new[] { (blob.Name, true), (blob.Name, false) })));
    await files.RestoreVersionAsync("151", stored[151].VersionTag);
    Assert.That(await ReadAsync(files, "151"), Is.EqualTo(Bytes(10_000, 151)));
  }

  [Test]
  public async Task ADeleteThatIsRefusedKeepsNoOtherFromBeingDone()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var stored = await files.UploadManyAsync(new[] { "a", "b", "c", "d" }.Select(name => new BlobUploadContent(name, Bytes(10, 1))));
    await files.UploadAsync("b", Bytes(10, 2));
    BlobDeletion[] blobs =
    [
      new("a", BlobConditions.IfVersion(stored[0].VersionTag)),
      new("b", BlobConditions.IfVersion(stored[1].VersionTag)),
      new(null),
      new("missing"),
      new("missing too", new(IfMatch: BlobConditions.AnyVersion)),
      new(new string('x', BlobNames.MaximumBlobLength + 1)),
      new("c", BlobConditions.CreateOnly),
      new("c", new(IfMatch: new string('x', BlobNames.MaximumConditionLength + 1))),
      new("d")
    ];
    var error = await Assert.ThrowsAsync<BlobDeleteManyException>(() => files.DeleteManyAsync(blobs));
    Assert.That(error.Results.Select(result => (result.Name, result.Deleted, result.Error?.GetType())), Is.EqualTo(new (string, bool, Type)[]
    {
      ("a", true, null), ("b", false, typeof(BlobConditionFailedException)), (null, false, error.Results[2].Error.GetType()), ("missing", false, null),
      ("missing too", false, typeof(BlobConditionFailedException)), (blobs[5].Name, false, typeof(ArgumentException)),
      ("c", false, typeof(BlobConditionFailedException)), ("c", false, typeof(ArgumentException)), ("d", true, null)
    }));
    Assert.That(error.Results[2].Error, Is.InstanceOf<ArgumentException>());
    Assert.That(error.Message, Does.StartWith("6 of 9 blobs were not deleted. The first is 'b': "));
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "b", "c" }));
    Assert.That((await files.GetStatisticsAsync()).Deletes, Is.EqualTo(2));

    // The server refuses a name on its own too, for a client that does not.
    var outcomes = await host.Store("files").Writes.DeleteManyAsync([new(null), new("b"), new("")], default);
    Assert.That(outcomes.Select(outcome => (outcome.Deleted, outcome.ErrorCode == null)), Is.EqualTo(new[] { (false, false), (true, true), (false, false) }));
  }

  [Test]
  public async Task ANameGivenTwiceIsDeletedOnce()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = true });
    await files.UploadAsync("a", Bytes(10, 1));
    await files.UploadAsync("b", Bytes(10, 1));
    var deleted = await files.DeleteManyAsync(["a", "b", "a", "a"]);
    Assert.That((deleted[1], deleted.Count(done => done)), Is.EqualTo((true, 2)));
    Assert.That((await files.GetStatisticsAsync()).Versions, Is.EqualTo(4));
  }

  [Test]
  public async Task ADamagedBlobIsDeleted()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    host.DamagesRecords = true;
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadManyAsync(new[] { "a", "bad", "c" }.Select(name => new BlobUploadContent(name, Bytes(10_000, 1))));
    host.Store("files").Core.Records.Upsert(BlobKeys.OfBlob("bad"), [250, 1, 2, 3]);
    Assert.That(await files.DeleteManyAsync(["a", "bad"]), Has.All.True);
    Assert.That(await NamesAsync(files), Is.EqualTo(new[] { "c" }));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(1));
  }

  /// <summary>A delete of 20 records that fails at one of them, before the tree deletes it or after.</summary>
  [TestCase(1, false, 0)]
  [TestCase(1, true, 1)]
  [TestCase(11, false, 10)]
  [TestCase(11, true, 11)]
  public async Task AFailedDeleteOfManyRecordsRecoversWhatItDeleted(int failsAt, bool afterTheTreeTookIt, int gone)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var blobs = Enumerable.Range(0, 20).Select(i => new BlobUploadContent($"{i:D2}", Bytes(i % 2 == 0 ? 10 : 10_000, i))).ToArray();
    await files.UploadManyAsync(blobs);
    var count = 0;
    void Fail(byte[] key)
    {
      if (BlobKeys.KindOf(key) == BlobKeys.Blob && ++count == failsAt)
        throw new IOException("Injected");
    }
    await FailingTree.RunAsync(host.Store("files"),
        async () => await Assert.ThrowsAsync<IOException>(() => files.DeleteManyAsync(blobs.Select(blob => blob.Name))),
        beforeDelete: afterTheTreeTookIt ? null : Fail, afterDelete: afterTheTreeTookIt ? Fail : null);

    // The container goes on if nothing was deleted, and else takes no change until a restart.
    Assert.That(host.Store("files").HasUnfinishedChange, Is.EqualTo(gone != 0));
    if (gone != 0)
    {
      await Assert.ThrowsAsync<InvalidOperationException>(() => files.DeleteManyAsync(["19"]));
      await host.RestartAsync();
      files = await host.Storage.GetContainerAsync("files");
    }
    // The keys of a group are deleted in their order.
    Assert.That(await NamesAsync(files), Is.EqualTo(blobs[gone..].Select(blob => blob.Name)));
    foreach (var blob in blobs[gone..])
      Assert.That(await ReadAsync(files, blob.Name), Is.EqualTo(blob.Content.ToArray()));
    var statistics = await files.GetStatisticsAsync();
    Assert.That((statistics.Blobs, statistics.Bytes), Is.EqualTo((20L - gone, blobs[gone..].Sum(blob => (long)blob.Content.Length))));
    Assert.That((await files.DeleteManyAsync(blobs.Select(blob => blob.Name))).Count(done => done), Is.EqualTo(20 - gone));
  }

  [Test]
  public async Task WhatStopsABatchDeleteLeavesTheConnectionUsable()
  {
    await using var host = await TestServer.StartAsync(root.FullName, user: "alice");
    var files = await host.Storage.CreateContainerAsync("files", new()
    {
      Permissions = new()
      {
        Everyone = BlobPermissions.None,
        Principals = new Dictionary<string, BlobPermissions> { ["alice"] = BlobPermissions.All, ["bob"] = BlobPermissions.Read }
      }
    });
    await files.UploadManyAsync(Enumerable.Range(0, 5000).Select(i => new BlobUploadContent($"{i}", Bytes(10, i))));
    IEnumerable<string> Names(Action<int> each = null) => Enumerable.Range(0, 5000).Select(i =>
    {
      each?.Invoke(i);
      return $"{i}";
    });
    Assert.Throws<ArgumentNullException>(() => files.DeleteManyAsync((IEnumerable<string>)null));
    Assert.Throws<ArgumentNullException>(() => files.DeleteManyAsync((IEnumerable<BlobDeletion>)null));
    Assert.That(await files.DeleteManyAsync(Array.Empty<string>()), Is.Empty);
    await using (var bob = await host.ConnectAsAsync("bob", "bob-secret-0123456789"))
    {
      var bobs = await bob.GetContainerAsync("files");
      await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bobs.DeleteManyAsync(Names()));
      Assert.That(BudgetOf(bob), Is.EqualTo(16));
    }
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.EqualTo(5000));

    await Assert.ThrowsAsync<InvalidOperationException>(() => files.DeleteManyAsync(Names(
        i => { if (i == 4500) throw new InvalidOperationException("The source failed."); })));
    using var cancelled = new CancellationTokenSource();
    await Assert.CatchAsync<OperationCanceledException>(() => files.DeleteManyAsync(Names(i => { if (i == 4500) cancelled.Cancel(); }), cancelled.Token));
    Assert.That(BudgetOf(host.Storage), Is.EqualTo(16));
    // Repeating a delete finishes it.
    Assert.That(await files.DeleteManyAsync(Names()), Has.Count.EqualTo(5000));
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.Zero);

    await host.Storage.DeleteContainerAsync("files");
    await Assert.ThrowsAsync<BlobContainerNotFoundException>(() => files.DeleteManyAsync(Names()));
  }

  [Test]
  public async Task DeletesAndUploadsOfTheSameNamesGoTogether([Values] bool versioning)
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files", new() { Versioning = versioning });
    var names = Enumerable.Range(0, 100).Select(i => $"{i:D2}").ToArray();
    var deleted = new int[4];
    await Task.WhenAll(Enumerable.Range(0, 8).Select(async worker =>
    {
      for (var round = 0; round < 20; ++round)
      {
        // Workers name them from different ends, so their groups meet halfway.
        var order = worker % 4 < 2 ? names : names.Reverse();
        if (worker % 2 == 0)
          await files.UploadManyAsync(order.Select(name => new BlobUploadContent(name, Bytes(round % 2 == 0 ? 10 : 10_000, round))));
        else
          deleted[worker / 2] += (await files.DeleteManyAsync(order)).Count(done => done);
      }
    }));
    Assert.That((await files.GetStatisticsAsync()).Deletes, Is.EqualTo(deleted.Sum()));
    foreach (var name in await NamesAsync(files))
      Assert.That(await ReadAsync(files, name), Has.Length.EqualTo(10).Or.Length.EqualTo(10_000));
    await files.DeleteManyAsync(names);
    Assert.That((await files.GetStatisticsAsync()).Blobs, Is.Zero);
    // The stop checks the totals against the records.
  }

  [Test]
  public void ARequestOrAReplyOfTooManyIsMalformed()
  {
    static T RoundTrip<T>(WireFields<T> fields, T value)
    {
      using var output = WireOutput.Take();
      fields.Write(new FormatWriter(output), value);
      var reader = new FormatReader(output.Written);
      return fields.Read(ref reader);
    }
    var blobs = Enumerable.Range(0, WireBlobs.MaximumBatchNames + 1).Select(i => new BlobDeletion($"{i}", i % 2 == 0 ? null : new("tag"))).ToArray();
    Assert.That(RoundTrip(WireDeleteOutcome.Requests, blobs[1..]), Is.EqualTo(blobs[1..]));
    Assert.Throws<InvalidDataException>(() => RoundTrip(WireDeleteOutcome.Requests, blobs));
    var outcomes = blobs.Select((_, i) => i % 3 == 0 ? new WireDeleteOutcome(false, "condition", "Changed.") : new(i % 3 == 1, null, null)).ToArray();
    Assert.That(RoundTrip(WireDeleteOutcome.Fields, outcomes[1..]), Is.EqualTo(outcomes[1..]));
    Assert.Throws<InvalidDataException>(() => RoundTrip(WireDeleteOutcome.Fields, outcomes));
  }
}
