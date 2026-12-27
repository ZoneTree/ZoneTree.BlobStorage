using System.Buffers;
using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class TransportTests
{
  static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
  DirectoryInfo root;

  [SetUp]
  public void Create() => root = Directory.CreateTempSubdirectory("transport-");

  [TearDown]
  public void Delete() => root.Delete(true);

  [Test]
  public async Task ControlRequestsAndLeaseRenewalsProgressWhileAllGeneralHandlersAreBusy()
  {
    await using var host = await TestServer.StartAsync(root.FullName, maxHandlers: 1);
    var files = await host.Storage.CreateContainerAsync("files");
    var core = host.Store("files").Core;
    await files.UploadAsync("source", new byte[WireBlobs.MaximumReplyBytes + 1]);
    await using var download = await files.DownloadAsync("source");
    Task copy, head;
    using (await core.Records.LockAsync(BlobKeys.OfBlob("copy")))
    {
      copy = files.CopyAsync("source", "copy");
      // The copy takes a second lease and holds the only general handler at the destination lock.
      await TestServer.WaitUntilAsync(() => core.Leases.Count == 2).WaitAsync(Timeout);
      head = files.GetPropertiesAsync("source");
      await host.Storage.Maintenance.GetStatusAsync().WaitAsync(Timeout);
      await Task.Delay(host.Lease + TimeSpan.FromMilliseconds(250));
      core.Leases.Expire();
      Assert.That(core.Leases.Count, Is.EqualTo(2), "The client must be able to renew its lease.");
      await download.DisposeAsync();
      await TestServer.WaitUntilAsync(() => core.Leases.Count == 1).WaitAsync(Timeout);
      Assert.That(head.IsCompleted, Is.False);
      Assert.That(copy.IsCompleted, Is.False);
    }
    await Task.WhenAll(copy, head).WaitAsync(Timeout);
    Assert.That(core.Leases.Count, Is.Zero);
  }

  [Test]
  public async Task ALeaseStaysReleasedWhenTheDownloadClosesDuringItsRenewal()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    await files.UploadAsync("source", new byte[WireBlobs.MaximumReplyBytes + 1]);
    // A client renews four times per lease. The downloads close around the moment of a renewal.
    await Task.WhenAll(Enumerable.Range(0, 400).Select(async i =>
    {
      await using var download = await files.DownloadAsync("source");
      await Task.Delay(host.Lease / 4 + TimeSpan.FromMilliseconds(i % 20 - 10));
    }));
    // Nothing expires a lease here, so one that came back would stay.
    var leases = host.Store("files").Core.Leases;
    await TestServer.WaitUntilAsync(() => leases.Count == 0, () => $"{leases.Count} leases are left.").WaitAsync(Timeout);
  }

  [TestCase(6)]
  [TestCase(1048579)]
  public async Task CancellingAPutReleasesTheHandlerAndLeavesTheConnectionUsable(int size)
  {
    await using var host = await TestServer.StartAsync(root.FullName, new() { InlineSize = 0 }, maxHandlers: 1);
    var files = await host.Storage.CreateContainerAsync("files");
    using var cancelled = new CancellationTokenSource();
    using (await host.Store("files").Core.Records.LockAsync(BlobKeys.OfBlob("blocked")))
    {
      var pending = files.UploadAsync("blocked", new byte[size], cancellationToken: cancelled.Token);
      await TestServer.WaitUntilAsync(() => host.Database.Volumes.BytesWritten > 0).WaitAsync(Timeout);
      await cancelled.CancelAsync();
      await Assert.CatchAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
      // Another general request can only finish once the blocked handler has ended.
      await host.Storage.SyncWalAsync().WaitAsync(Timeout);
    }
    await Assert.ThrowsAsync<BlobNotFoundException>(() => files.GetPropertiesAsync("blocked"));
    await files.UploadAsync("blocked", "next"u8.ToArray());
    Assert.That((await files.GetPropertiesAsync("blocked")).Size, Is.EqualTo(4));
  }

  [Test]
  public async Task ReusedRequestBuffersAndOverlappingRepliesKeepEachInlineVersionIntact()
  {
    await using var host = await TestServer.StartAsync(root.FullName, new() { InlineSize = 65536 });
    var files = await host.Storage.CreateContainerAsync("files");
    var payloads = Enumerable.Range(0, 32).Select(i =>
        Enumerable.Repeat((byte)i, (i % 3) switch { 0 => 256, 1 => 4096, _ => 65536 }).ToArray()).ToArray();
    for (var i = 0; i < payloads.Length; ++i)
      await files.UploadAsync($"n{i}", payloads[i]);

    await Task.WhenAll(Enumerable.Range(0, 128).Select(async index =>
    {
      var i = index % payloads.Length;
      await using var download = await files.DownloadAsync($"n{i}");
      var bytes = new byte[payloads[i].Length];
      await download.Content.ReadExactlyAsync(bytes);
      Assert.That(bytes.AsSpan().SequenceEqual(payloads[i]), Is.True);
    })).WaitAsync(Timeout);
  }

  [Test]
  public async Task ConcurrentUploadBodiesAndDownloadsKeepTheirOwnSlicesAcrossTheStreamingThreshold()
  {
    await using var host = await TestServer.StartAsync(root.FullName);
    var files = await host.Storage.CreateContainerAsync("files");
    var content = new byte[256 * 1024];
    new Random(123).NextBytes(content);
    await Task.WhenAll(Enumerable.Range(0, 96).Select(async i =>
    {
      var slice = content.AsMemory(i * 23, 80 * 1024 + i - 1);
      await files.UploadAsync($"body{i}", slice);
      await using var download = await files.DownloadAsync($"body{i}");
      var result = new byte[slice.Length];
      await download.Content.ReadExactlyAsync(result);
      Assert.That(result.AsSpan().SequenceEqual(slice.Span), Is.True);
      Assert.That(download.Content.ReadByte(), Is.EqualTo(-1));
    })).WaitAsync(Timeout);
  }

  [Test]
  public void OversizeEncodingsFailBeforeSendingAndReleaseTheirBuffers()
  {
    var target = new ArrayBufferWriter<byte>();
    var message = new WireMessage<int>(0, static (writer, _) =>
    {
      writer.WriteByte(1);
      writer.Reserve(WireBlobs.MaxMessageBytes);
    });
    Assert.Throws<ArgumentOutOfRangeException>(() => WireCodec.Shared.Serialize(message, target));
    var fields = new WireFields<int>(static (writer, _) =>
    {
      writer.WriteByte(1);
      writer.Buffer.Advance(WireBlobs.MaxPayloadBytes);
    }, static (ref FormatReader reader) => reader.ReadInt());
    var request = new SocketRequest(1, WireBlobs.Service, WireBlobs.Head, default);
    Assert.Throws<ArgumentOutOfRangeException>(() => WireOutput.Reply(request, fields, 0));
    target.Clear();
    WireCodec.Shared.Serialize(WireTarget.Id(1), target);
    Assert.That(target.WrittenCount, Is.EqualTo(1));
  }

  [TestCase(0)]
  [TestCase(1025)]
  public async Task InvalidHandlerLimitFailsBeforeOpeningStorage(int count)
  {
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        await ZoneTreeBlobServer.StartAsync(new() { DataDirectory = root.FullName, MaxConcurrentHandlers = count }));
    Assert.That(root.GetFileSystemInfos(), Is.Empty);
  }
}
