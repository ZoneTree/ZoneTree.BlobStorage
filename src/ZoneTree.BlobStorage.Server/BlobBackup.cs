using System.Globalization;
using ZoneTree.AbstractFileStream;
using ZoneTree.Logging;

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
    if (unavailable.Count != 0)
      Logger.LogWarning($"Backup '{name}' leaves out the unavailable containers {string.Join(", ", unavailable)}.");
    var root = Path.Combine(DataDirectory, "backups");
    Directory.CreateDirectory(root);
    var target = Path.Combine(root, name);
    if (Directory.Exists(target))
      throw new InvalidOperationException("The backup already exists.");
    var pending = Path.Combine(root, $".pending-{Guid.NewGuid():N}");
    Directory.CreateDirectory(pending);
    List<BlobBackups> sources = [];
    try
    {
      ContainerRecord[] items;
      long last;
      IZoneTreeIterator<byte[], byte[]> snapshot;
      using (await catalogWrites.EnterAsync(token).ConfigureAwait(false))
      {
        lock (retention)
        {
          items = [.. catalog.Entries.Values.Select(entry => entry.Item).OrderBy(item => item.Id)];
          last = Metadata.Last;
          foreach (var item in items)
            if (!item.Excluded)
              sources.Add(new BlobBackups(Store(item.Id)));
          snapshot = Metadata.Tree.CreateIterator(IteratorType.Snapshot, contributeToTheBlockCache: false);
          try
          {
            foreach (var source in sources)
              source.Capture();
          }
          catch
          {
            snapshot.Dispose();
            throw;
          }
        }
      }
      using (snapshot)
      {
        var records = Directory.CreateDirectory(Path.Combine(pending, "records"));
        foreach (var source in sources)
        {
          var id = source.Id.ToString(CultureInfo.InvariantCulture);
          BlobSnapshot.Write(Path.Combine(records.FullName, id), snapshot, source.Id, token);
        }
        FileStreamProvider.SyncDirectory(records.FullName);
      }
      foreach (var source in sources)
      {
        token.ThrowIfCancellationRequested();
        var directory = Directory.CreateDirectory(Path.Combine(pending, "blobs", source.Id.ToString(CultureInfo.InvariantCulture)));
        foreach (var (number, length) in source.Files)
        {
          var file = BlobVolume.FileName(number);
          await CopyVolumeAsync(Path.Combine(Volumes.DirectoryOf(source.Id), file), Path.Combine(directory.FullName, file), length, token)
              .ConfigureAwait(false);
        }
        FileStreamProvider.SyncDirectory(directory.FullName);
      }
      if (sources.Count != 0)
        FileStreamProvider.SyncDirectory(Path.Combine(pending, "blobs"));
      using (var file = File.Create(Path.Combine(pending, "manifest")))
      {
        file.Write(EncodeCatalog(last, items));
        file.Flush(true);
      }
      FileStreamProvider.SyncDirectory(pending);
      Directory.Move(pending, target);
      FileStreamProvider.SyncDirectory(root);
      Interlocked.Increment(ref Work.Backups);
      Interlocked.Exchange(ref Work.LastBackup, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
    catch
    {
      Interlocked.Increment(ref Work.FailedBackups);
      throw;
    }
    finally
    {
      foreach (var source in sources)
        source.Dispose();
      if (Directory.Exists(pending))
        Directory.Delete(pending, recursive: true);
    }
  }

  /// <summary>When the newest backup in the data directory completed, in seconds since 1970; zero for none.</summary>
  static long LastBackup(string directory)
  {
    try
    {
      var root = new DirectoryInfo(Path.Combine(directory, "backups"));
      return !root.Exists ? 0 : root.EnumerateDirectories().Where(static backup => backup.Name[0] != '.')
          .Select(static backup => new FileInfo(Path.Combine(backup.FullName, "manifest"))).Where(static manifest => manifest.Exists)
          .Select(static manifest => new DateTimeOffset(manifest.LastWriteTimeUtc).ToUnixTimeSeconds()).DefaultIfEmpty().Max();
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
      // Backups are no part of the storage, which opens without them.
      return 0;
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

  internal static async Task RestoreAsync(string backup, string dataDirectory, CancellationToken token, BlobStorageOptions storage)
  {
    storage.Validate();
    var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
    if (Path.Exists(target))
      throw new IOException("Restore requires a new data directory.");
    var bytes = await File.ReadAllBytesAsync(Path.Combine(backup, "manifest"), token).ConfigureAwait(false);
    var (last, items) = ReadCatalog(bytes);
    var pending = target + $".restore-{Guid.NewGuid():N}";
    Directory.CreateDirectory(pending);
    try
    {
      var files = new LocalFileStreamProvider();
      using (var metadata = await BlobMetadata.OpenAsync(pending, storage: storage).ConfigureAwait(false))
      {
        if (last > 0)
          metadata.Advance(last);
        foreach (var item in items)
        {
          token.ThrowIfCancellationRequested();
          metadata.Put(item);
          if (item.Excluded)
            continue;
          var id = item.Id.ToString(CultureInfo.InvariantCulture);
          var records = Path.Combine(backup, "records", id);
          BlobSnapshot.Read(records, metadata.Tree, item.Id, token);
          var directory = Directory.CreateDirectory(Path.Combine(pending, "blobs", id));
          foreach (var path in Directory.EnumerateFiles(Path.Combine(backup, "blobs", id), "*.volume"))
            await CopyVolumeAsync(path, Path.Combine(directory.FullName, Path.GetFileName(path)), new FileInfo(path).Length, token).ConfigureAwait(false);
          files.SyncDirectory(directory.FullName);
        }
        await metadata.SyncAsync().ConfigureAwait(false);
      }
      if (Directory.Exists(Path.Combine(pending, "blobs")))
        files.SyncDirectory(Path.Combine(pending, "blobs"));
      files.SyncDirectory(pending);
      // Replay captured intents and check live volume lengths before publishing the root.
      await using (var restored = await OpenAsync(pending, storage, new Logging.ConsoleLogger()).ConfigureAwait(false))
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
