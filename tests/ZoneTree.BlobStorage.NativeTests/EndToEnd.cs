using System.Net;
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
    }
    Console.WriteLine("Authenticated uploads, downloads, batches, overwrite, restart, resume, copy and range passed.");
  }

  static readonly BlobContainerRetention Rules = new() { MaximumVersions = 5, MaximumUploadIdleTime = TimeSpan.FromDays(1) };

  static ValueTask<ZoneTreeBlobClient> ConnectAsync(ZoneTreeBlobServer server) => ZoneTreeBlobClient.ConnectAsync(new()
  {
    UserName = "admin",
    Password = "native-test",
    Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
  });
}
