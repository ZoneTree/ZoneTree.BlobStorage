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
      await host.Storage.BackupAsync("first");
      await Assert.ThrowsAsync<InvalidOperationException>(() => host.Storage.BackupAsync("first"));
      await Assert.ThrowsAsync<ArgumentException>(() => host.Storage.BackupAsync("../bad"));
      await keep.DeleteAsync("image");
      var backup = Path.Combine(source, "backups", "first");
      await ZoneTreeBlobServer.RestoreAsync(backup, target);
      await Assert.ThrowsAsync<IOException>(() => ZoneTreeBlobServer.RestoreAsync(backup, target));
      var damaged = Path.Combine(root.FullName, "damaged");
      var file = Directory.EnumerateFiles(backup, "*.volume", SearchOption.AllDirectories).First();
      using (var stream = File.OpenWrite(file))
        stream.SetLength(4096);
      await Assert.ThrowsAsync<InvalidDataException>(() => ZoneTreeBlobServer.RestoreAsync(backup, damaged));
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
