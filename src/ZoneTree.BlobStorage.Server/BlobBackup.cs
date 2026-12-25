using System.Globalization;
using ZoneTree.AbstractFileStream;
using ZoneTree.Backup;

namespace ZoneTree.BlobStorage.Server;

internal sealed partial class BlobDatabase
{
  readonly AsyncGate backups = new();

  internal async Task BackupAsync(string name, CancellationToken token)
  {
    if (string.IsNullOrEmpty(name) || name.Length > 128 || !char.IsAsciiLetterOrDigit(name[0]) ||
        name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
      throw new ArgumentException("Expected a simple backup name.", nameof(name));
    using var held = await backups.EnterAsync(token).ConfigureAwait(false);
    var root = Path.Combine(DataDirectory, "backups");
    Directory.CreateDirectory(root);
    var target = Path.Combine(root, name);
    if (Directory.Exists(target))
      throw new InvalidOperationException("The backup already exists.");
    var pending = Path.Combine(root, $".pending-{Guid.NewGuid():N}");
    Directory.CreateDirectory(pending);
    try
    {
      ContainerRecord[] items;
      long last;
      lock (gate)
      {
        items = [.. catalog.Values];
        last = nextId;
      }
      foreach (var item in items)
      {
        token.ThrowIfCancellationRequested();
        if (item.Excluded)
          continue;
        var store = Store(item.Id);
        var id = item.Id.ToString(CultureInfo.InvariantCulture);
        var source = new BlobBackups(store.Core);
        var lease = Guid.NewGuid();
        var (kept, next) = source.KeepVolumes(lease);
        try
        {
          var renew = Options.DownloadLease / 3;
          await using var timer = new Timer(_ => source.RenewLease(lease, kept), null, renew, renew);
          using var backup = store.Core.Records.Storage.CreateLiveBackup(Path.Combine(pending, "records", id));
          backup.Start();
          await backup.CreateGenerationAsync(token).ConfigureAwait(false);
          var volumes = source.VolumesToBackUp(kept.ToHashSet(), next);
          source.RenewLease(lease, volumes.Select(v => v.Number));
          var directory = Directory.CreateDirectory(Path.Combine(pending, "blobs", id));
          foreach (var (number, length) in volumes)
          {
            var file = BlobVolume.FileName(number);
            await CopyVolumeAsync(Path.Combine(Volumes.DirectoryOf(item.Id), file), Path.Combine(directory.FullName, file), length, token)
                .ConfigureAwait(false);
          }
          FileStreamProvider.SyncDirectory(directory.FullName);
        }
        finally { source.ReleaseLease(lease); }
      }
      using (var file = File.Create(Path.Combine(pending, "manifest")))
      {
        file.Write(EncodeCatalog(last, items));
        file.Flush(true);
      }
      FileStreamProvider.SyncDirectory(pending);
      Directory.Move(pending, target);
      FileStreamProvider.SyncDirectory(root);
    }
    finally
    {
      if (Directory.Exists(pending))
        Directory.Delete(pending, recursive: true);
    }
  }

  static async Task CopyVolumeAsync(string source, string destination, long length, CancellationToken token)
  {
    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
    var buffer = new byte[1024 * 1024];
    while (length > 0)
    {
      var chunk = buffer.AsMemory(0, (int)Math.Min(length, buffer.Length));
      await input.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
      await output.WriteAsync(chunk, token).ConfigureAwait(false);
      length -= chunk.Length;
    }
    output.Flush(true);
  }

  internal static async Task RestoreAsync(string backup, string dataDirectory, CancellationToken token)
  {
    var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
    if (Path.Exists(target))
      throw new IOException("Restore requires a new data directory.");
    var bytes = await File.ReadAllBytesAsync(Path.Combine(backup, "manifest"), token).ConfigureAwait(false);
    var (_, items) = ReadCatalog(bytes);
    var pending = target + $".restore-{Guid.NewGuid():N}";
    Directory.CreateDirectory(pending);
    try
    {
      foreach (var item in items)
      {
        token.ThrowIfCancellationRequested();
        var id = item.Id.ToString(CultureInfo.InvariantCulture);
        var factory = new ZoneTreeFactory<byte[], byte[]>().SetDataDirectory(Path.Combine(pending, "records", id));
        if (item.Excluded)
        {
          factory.Create().Dispose();
          continue;
        }
        using var tree = await factory.RestoreFromLatestLiveBackup(Path.Combine(backup, "records", id)).ConfigureAwait(false);
        var directory = Directory.CreateDirectory(Path.Combine(pending, "blobs", id));
        foreach (var path in Directory.EnumerateFiles(Path.Combine(backup, "blobs", id), "*.volume"))
          await CopyVolumeAsync(path, Path.Combine(directory.FullName, Path.GetFileName(path)), new FileInfo(path).Length, token).ConfigureAwait(false);
      }
      using (var file = File.Create(Path.Combine(pending, "catalog")))
      {
        file.Write(bytes);
        file.Flush(true);
      }
      // Replay captured intents and check live volume lengths before publishing the root.
      using (var restored = new BlobDatabase(pending, new BlobStorageOptions(), new Logging.ConsoleLogger()))
      {
        foreach (var store in restored.Snapshot())
          foreach (var (record, live) in store.Core.Volumes.Snapshot())
          {
            if (live == 0)
              continue;
            var file = new FileInfo(Path.Combine(restored.Volumes.DirectoryOf(store.Id), BlobVolume.FileName(record.Number)));
            if (!file.Exists || file.Length < store.Core.Volumes.ReachedOf(record.Number))
              throw new InvalidDataException($"Missing or short volume {record.Number} in '{store.Name}'.");
          }
      }
      Directory.Move(pending, target);
      new LocalFileStreamProvider().SyncDirectory(Path.GetDirectoryName(target));
    }
    finally
    {
      if (Directory.Exists(pending))
        Directory.Delete(pending, recursive: true);
    }
  }
}
