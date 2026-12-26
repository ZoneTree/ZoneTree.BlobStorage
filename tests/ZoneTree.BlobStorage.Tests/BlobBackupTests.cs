using ZoneTree.BlobStorage.Server;

namespace ZoneTree.BlobStorage.Server.Tests;

public sealed class BlobBackupTests
{
  [Test]
  public async Task BackupRestoresCapturedBlobsAndLeavesExcludedContainersEmpty()
  {
    var root = Directory.CreateTempSubdirectory("backup-");
    try
    {
      var source = Path.Combine(root.FullName, "source");
      var target = Path.Combine(root.FullName, "restored");
      var bytes = new byte[5 * 1024 * 1024];
      new Random(11).NextBytes(bytes);
      await using var host = await TestServer.StartAsync(source);
      var keep = await host.Storage.CreateContainerAsync("keep", new() { Versioning = true });
      var skip = await host.Storage.CreateContainerAsync("skip", new() { ExcludedFromBackups = true });
      await keep.UploadAsync("image", bytes);
      await skip.UploadAsync("temp", bytes);
      await host.Storage.Backups.CreateAsync("first");
      await Assert.ThrowsAsync<InvalidOperationException>(() => host.Storage.Backups.CreateAsync("first"));
      await Assert.ThrowsAsync<ArgumentException>(() => host.Storage.Backups.CreateAsync("../bad"));
      await keep.DeleteAsync("image");
      var backup = BlobBackupLocation.InDirectory(Path.Combine(source, "backups"));
      await backup.RestoreAsync("first", target);
      await Assert.ThrowsAsync<IOException>(() => backup.RestoreAsync("first", target));
      var damaged = Path.Combine(root.FullName, "damaged");
      var file = Directory.EnumerateFiles(Path.Combine(source, "backups", "volumes"), "*", SearchOption.AllDirectories).First();
      using (var stream = File.OpenWrite(file))
        stream.SetLength(4096);
      await Assert.ThrowsAsync<InvalidDataException>(() => backup.RestoreAsync("first", damaged));
      Assert.That(Directory.Exists(damaged), Is.False);
      await using var restored = await TestServer.StartAsync(target);
      var files = await restored.Storage.GetContainerAsync("keep");
      await using var download = await files.DownloadAsync("image");
      using var read = new MemoryStream();
      await download.Content.CopyToAsync(read);
      Assert.That(read.ToArray(), Is.EqualTo(bytes));
      var excluded = await restored.Storage.GetContainerAsync("skip");
      Assert.That((await excluded.ListAsync()).Blobs, Is.Empty);
    }
    finally { root.Delete(true); }
  }
}
