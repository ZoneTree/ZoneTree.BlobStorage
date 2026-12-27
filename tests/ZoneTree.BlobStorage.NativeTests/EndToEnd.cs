using System.Buffers;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server;

internal static class EndToEnd
{
  internal static async Task RunAsync(string directory)
  {
    var options = new ZoneTreeBlobServerOptions
    {
      DataDirectory = directory,
      Users = [ZoneTreeBlobUser.Create("admin", "native-test", isAdmin: true)],
      EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)]
    };
    var bytes = new byte[9 * 1024 * 1024 + 19];
    new Random(33).NextBytes(bytes);
    string uploadId;
    // Many blobs in batches: in their records, in volumes, and one that goes alone.
    var many = Enumerable.Range(0, 600).Select(i => new BlobUploadContent($"many/{i}",
        bytes.AsMemory(i, i == 300 ? 300_000 : i % 3 == 0 ? 20_000 : i))).ToArray();
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    await using (var client = await ConnectAsync(server))
    {
      var container = await client.CreateContainerAsync("photos", new() { Versioning = true });
      await client.SetContainerRetentionAsync("photos", Rules);
      await container.UploadAsync("image", new MemoryStream(bytes));
      await using var opened = await container.DownloadAsync("image");
      await container.UploadAsync("image", "overwritten"u8.ToArray());
      using var memory = new MemoryStream();
      await opened.Content.CopyToAsync(memory);
      if (!bytes.AsSpan().SequenceEqual(memory.ToArray()))
        throw new InvalidDataException("A download changed during overwrite.");
      if ((await container.UploadManyAsync(many)).Count != many.Length)
        throw new InvalidDataException("A batch upload lost blobs.");
      var upload = await container.BeginUploadAsync("resumable");
      uploadId = upload.Id;
      await upload.UploadPartAsync(1, bytes);
    }
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    await using (var client = await ConnectAsync(server))
    {
      if ((await client.GetContainerPropertiesAsync("photos")).Retention != Rules)
        throw new InvalidDataException("The retention rules changed after restart.");
      var container = await client.GetContainerAsync("photos");
      var next = 0;
      await foreach (var (name, download) in container.DownloadManyAsync(many.Select(blob => blob.Name)))
      {
        await using var content = download;
        using var memory = new MemoryStream();
        await content.Content.CopyToAsync(memory);
        if (name != many[next].Name || !many[next++].Content.Span.SequenceEqual(memory.ToArray()))
          throw new InvalidDataException("A blob of a batch changed after restart.");
      }
      if (next != many.Length)
        throw new InvalidDataException("A batch download lost blobs.");
      var deleted = await container.DeleteManyAsync(many.Select(blob => blob.Name).Append("missing"));
      if (deleted.Count(done => done) != many.Length || deleted[^1] || (await container.ListAsync(new() { Prefix = "many/" })).Blobs.Count != 0)
        throw new InvalidDataException("A batch delete left blobs.");
      var upload = await container.ResumeUploadAsync(uploadId);
      await upload.UploadPartAsync(2, new byte[] { 1, 2, 3 });
      await upload.CompleteAsync();
      await container.CopyAsync("resumable", "copy");
      await using var range = await container.DownloadAsync("copy", new() { Offset = bytes.Length - 1 });
      var result = new byte[4];
      await range.Content.ReadExactlyAsync(result);
      if (!result.AsSpan().SequenceEqual(new byte[] { bytes[^1], 1, 2, 3 }))
        throw new InvalidDataException("Multipart range changed after restart.");
      CheckMetrics(server);
      await CheckEncryptionAsync(await client.CreateContainerAsync("private"), bytes);
    }
    Console.WriteLine("Authenticated uploads, downloads, batches, overwrite, restart, resume, copy, range, metrics and client encryption passed.");
  }

  static async Task CheckEncryptionAsync(IBlobContainer container, byte[] bytes)
  {
    var (key, newKey) = (BlobEncryptionKey.Create("first"), BlobEncryptionKey.Create("second"));
    var files = container.WithEncryption(new BlobEncryptionOptions { Key = key, NameKey = key });
    await files.UploadAsync("folder/blob", new MemoryStream(bytes), new() { ContentType = "a/b" });
    var upload = await files.BeginUploadAsync("folder/parts");
    await upload.UploadPartAsync(1, bytes);
    await upload.UploadPartAsync(2, bytes);
    await upload.CompleteAsync();
    await files.RenameAsync("folder/parts", "folder/renamed");
    files = container.WithEncryption(new BlobEncryptionOptions { Key = newKey, OlderKeys = [BlobEncryptionKey.Parse(key.Export())], NameKey = key });
    if (await files.ChangeKeyAsync() != 2)
      throw new InvalidDataException("The key of the encrypted blobs did not change.");
    foreach (var (name, offset) in new[] { ("folder/blob", 70_000), ("folder/renamed", bytes.Length + 70_000) })
    {
      await using var download = await files.DownloadAsync(name, new() { Offset = offset });
      using var memory = new MemoryStream();
      await download.Content.CopyToAsync(memory);
      if (!bytes.AsSpan(70_000).SequenceEqual(memory.ToArray()))
        throw new InvalidDataException($"The encrypted blob {name} changed.");
    }
    if ((await files.GetPropertiesAsync("folder/blob")).ContentType != "a/b" || (await files.ListAsync(new() { Prefix = "folder/" })).Blobs.Count != 2)
      throw new InvalidDataException("The encrypted properties or names changed.");
    await container.UploadAsync("folder", bytes.AsMemory(0, 100));
    try
    {
      await files.ListAsync();
      throw new InvalidDataException("A name that is not encrypted was listed.");
    }
    catch (BlobDecryptionException) { }
  }

  static void CheckMetrics(ZoneTreeBlobServer server)
  {
    const string blobs = "ztblob.blobs";
    long listened = -1;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, listener) =>
    {
      if (instrument.Meter.Name == ZoneTreeBlobServer.MeterName && instrument.Name == blobs)
        listener.EnableMeasurementEvents(instrument);
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => listened = value);
    listener.Start();
    listener.RecordObservableInstruments();
    var output = new ArrayBufferWriter<byte>();
    server.WriteMetrics(output);
    // The image, the completed upload and its copy.
    if (listened != 3 || !Encoding.UTF8.GetString(output.WrittenSpan).Contains("\nztblob_blobs 3\n", StringComparison.Ordinal))
      throw new InvalidDataException($"The metrics report {listened} blobs.");
  }

  static readonly BlobContainerRetention Rules = new()
  {
    MaximumVersions = 5,
    MaximumUploadIdleTime = TimeSpan.FromDays(1),
    Expiration = [new() { Prefix = "temp/", MaximumAge = TimeSpan.FromDays(30) }]
  };

  static ValueTask<ZoneTreeBlobClient> ConnectAsync(ZoneTreeBlobServer server) => ZoneTreeBlobClient.ConnectAsync(new()
  {
    UserName = "admin",
    Password = "native-test",
    Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
  });
}
