using System.Net;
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
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    await using (var client = await ConnectAsync(server))
    {
      var container = await client.CreateContainerAsync("photos", new() { Versioning = true });
      await container.UploadAsync("image", new MemoryStream(bytes));
      await using var opened = await container.DownloadAsync("image");
      await container.UploadAsync("image", "overwritten"u8.ToArray());
      using var memory = new MemoryStream();
      await opened.Content.CopyToAsync(memory);
      if (!bytes.AsSpan().SequenceEqual(memory.ToArray()))
        throw new InvalidDataException("A download changed during overwrite.");
      var upload = await container.BeginUploadAsync("resumable");
      uploadId = upload.Id;
      await upload.UploadPartAsync(1, bytes);
    }
    await using (var server = await ZoneTreeBlobServer.StartAsync(options))
    await using (var client = await ConnectAsync(server))
    {
      var container = await client.GetContainerAsync("photos");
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
    Console.WriteLine("Authenticated uploads, downloads, overwrite, restart, resume, copy and range passed.");
  }

  static ValueTask<ZoneTreeBlobClient> ConnectAsync(ZoneTreeBlobServer server) => ZoneTreeBlobClient.ConnectAsync(new()
  {
    UserName = "admin",
    Password = "native-test",
    Port = ((IPEndPoint)server.LocalEndPoints[0]).Port
  });
}
