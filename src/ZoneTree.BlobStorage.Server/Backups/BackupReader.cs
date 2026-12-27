using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Win32.SafeHandles;
using ZoneTree.AbstractFileStream;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Lists, checks and restores the backups at a location, which needs nothing of the server that made them.</summary>
internal static class BackupReader
{
  const int ChunksAtOnce = 8;
  const int VolumesAtOnce = 4;
  const int NamedProblems = 10;

  internal static async Task<List<BackupObject>> PointsAsync(IBackupTarget target, CancellationToken token)
  {
    var points = new List<BackupObject>();
    await foreach (var point in target.ListAsync(BackupNames.Points, token).ConfigureAwait(false))
      if (BackupNames.IsPoint(point.Name[BackupNames.Points.Length..]))
        points.Add(point with { Name = point.Name[BackupNames.Points.Length..] });
    return points;
  }

  /// <summary>Lists the backups, newest first.</summary>
  internal static async Task<IReadOnlyList<BlobBackup>> ListAsync(IBackupTarget target, CancellationToken token)
  {
    var points = await PointsAsync(target, token).ConfigureAwait(false);
    var backups = new ConcurrentBag<BlobBackup>();
    await Parallel.ForEachAsync(points, new ParallelOptions { MaxDegreeOfParallelism = ChunksAtOnce, CancellationToken = token }, async (point, stop) =>
    {
      try
      {
        var stream = await target.OpenAsync(BackupNames.Point(point.Name), stop).ConfigureAwait(false);
        if (stream == null)
          return;
        await using (stream.ConfigureAwait(false))
          backups.Add(await BackupManifest.ReadSummaryAsync(point.Name, stream, stop).ConfigureAwait(false));
      }
      catch (Exception error) when (error is InvalidDataException || target.IsDamage(error))
      {
        backups.Add(new(point.Name, BackupNames.TryParseAutomatic(point.Name, out var time) ? time : point.ModifiedAt, 0, 0, 0, 0, IsDamaged: true));
      }
    }).ConfigureAwait(false);
    return [.. backups.OrderByDescending(static backup => backup.CreatedAt).ThenByDescending(static backup => backup.Name, StringComparer.Ordinal)];
  }

  /// <exception cref="InvalidOperationException">There is no such backup.</exception>
  /// <exception cref="InvalidDataException">Its manifest is damaged.</exception>
  internal static async Task<BackupManifest> LoadAsync(IBackupTarget target, string name, CancellationToken token)
  {
    try
    {
      var bytes = await target.ReadAsync(BackupNames.Point(name), token).ConfigureAwait(false)
          ?? throw new InvalidOperationException($"There is no backup '{name}'.");
      return BackupManifest.Decode(name, bytes);
    }
    catch (Exception error) when (target.IsDamage(error))
    {
      throw new InvalidDataException($"The description of backup '{name}' is damaged. {error.Message}", error);
    }
  }

  static async Task<BackupManifest> FindAsync(IBackupTarget target, string name, CancellationToken token)
  {
    if (name != null)
    {
      BackupNames.ValidatePoint(name);
      return await LoadAsync(target, name, token).ConfigureAwait(false);
    }
    var newest = (await ListAsync(target, token).ConfigureAwait(false)).FirstOrDefault(static backup => !backup.IsDamaged)
        ?? throw new InvalidOperationException("There is no backup at the location.");
    return await LoadAsync(target, newest.Name, token).ConfigureAwait(false);
  }

  /// <summary>Reads the rows of a chunk; null if it is missing or damaged.</summary>
  static async Task<byte[]> ReadChunkAsync(IBackupTarget target, ReadOnlyMemory<byte> hash, CancellationToken token)
  {
    try
    {
      var content = await target.ReadAsync(BackupNames.Chunk(hash.Span), token).ConfigureAwait(false);
      return content != null && RecordChunks.TryDecode(content, hash.Span, out var rows) ? rows : null;
    }
    catch (Exception error) when (target.IsDamage(error))
    {
      return null;
    }
  }

  /// <summary>Reads a piece, into a file unless that is null; false if it is missing or damaged.</summary>
  static async Task<bool> ReadPieceAsync(IBackupTarget target, string name, VolumePiece piece, SafeFileHandle file, long length, CancellationToken token)
  {
    Stream content;
    try
    {
      content = await target.OpenAsync(name, token).ConfigureAwait(false);
    }
    catch (Exception error) when (target.IsDamage(error))
    {
      return false;
    }
    if (content == null)
      return false;
    await using (content.ConfigureAwait(false))
    {
      try
      {
        return await VolumePieces.TryReadAsync(content, name, piece, file, length, token).ConfigureAwait(false);
      }
      // A restore writes too, and its full disk is no damage.
      catch (Exception error) when (file == null && target.IsDamage(error))
      {
        return false;
      }
    }
  }

  // The retention rules of the server can let a backup go while it is read.
  static async Task ThrowIfDeletedAsync(IBackupTarget target, string name, CancellationToken token)
  {
    var stream = await target.OpenAsync(BackupNames.Point(name), token).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"Backup '{name}' was deleted while it was being read.");
    await stream.DisposeAsync().ConfigureAwait(false);
  }

  internal static async Task<BlobBackup> VerifyAsync(IBackupTarget target, string name, bool removeDamaged, CancellationToken token)
  {
    var manifest = await FindAsync(target, name, token).ConfigureAwait(false);
    var damaged = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
    await Parallel.ForEachAsync(manifest.Containers.SelectMany(static container => container.ChunkHashes()).DistinctBy(static hash => BackupNames.Chunk(hash.Span)),
        new ParallelOptions { MaxDegreeOfParallelism = ChunksAtOnce, CancellationToken = token }, async (hash, stop) =>
        {
          if (await ReadChunkAsync(target, hash, stop).ConfigureAwait(false) == null)
            damaged[BackupNames.Chunk(hash.Span)] = 0;
        }).ConfigureAwait(false);
    var pieces = manifest.Containers.SelectMany(static container => container.Volumes.SelectMany(container.PiecesOf));
    await Parallel.ForEachAsync(pieces, new ParallelOptions { MaxDegreeOfParallelism = VolumesAtOnce, CancellationToken = token }, async (piece, stop) =>
    {
      if (!await ReadPieceAsync(target, piece.Name, piece.Piece, null, 0, stop).ConfigureAwait(false))
        damaged[piece.Name] = 0;
    }).ConfigureAwait(false);
    if (damaged.IsEmpty)
      return manifest.Summary;
    await ThrowIfDeletedAsync(target, manifest.Summary.Name, token).ConfigureAwait(false);
    var names = damaged.Keys.Order(StringComparer.Ordinal).ToArray();
    if (removeDamaged)
      await target.DeleteAsync(names, token).ConfigureAwait(false);
    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
        $"Backup '{manifest.Summary.Name}' is incomplete. {names.Length} of its objects are missing or damaged: {string.Join(", ", names.Take(NamedProblems))}{(names.Length > NamedProblems ? ", and more" : "")}.") +
        (removeDamaged ? " The damaged ones were deleted, and the next backup sends again what the server still has." : ""));
  }

  internal static async Task<BlobBackup> RestoreAsync(IBackupTarget source, string name, string dataDirectory, BlobStorageOptions storage, CancellationToken token)
  {
    storage.Validate();
    var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
    if (Path.Exists(directory))
      throw new IOException("Restore requires a new data directory.");
    var manifest = await FindAsync(source, name, token).ConfigureAwait(false);
    name = manifest.Summary.Name;
    var (last, items) = BlobDatabase.ReadCatalog(manifest.Catalog);
    if (!items.Where(static item => !item.Excluded).Select(static item => item.Id).Order().SequenceEqual(manifest.Containers.Select(static container => container.Id).Order()))
      throw new InvalidDataException($"The containers of backup '{name}' do not match its catalog.");
    var pending = directory + $".restore-{Guid.NewGuid():N}";
    Directory.CreateDirectory(pending);
    try
    {
      var files = new LocalFileStreamProvider();
      using (var metadata = await BlobMetadata.OpenAsync(pending, storage: storage).ConfigureAwait(false))
      {
        if (last > 0)
          metadata.Advance(last);
        foreach (var item in items)
          metadata.Put(item);
        var chunks = manifest.Containers.SelectMany(static container => container.ChunkHashes().Select(hash => (container.Id, Hash: hash)));
        await Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = ChunksAtOnce, CancellationToken = token }, async (chunk, stop) =>
        {
          var rows = await ReadChunkAsync(source, chunk.Hash, stop).ConfigureAwait(false);
          if (rows == null)
            throw await DamagedAsync(source, name, BackupNames.Chunk(chunk.Hash.Span), stop).ConfigureAwait(false);
          RecordChunks.Restore(rows, metadata.Tree, chunk.Id);
        }).ConfigureAwait(false);
        var blobs = Path.Combine(pending, "blobs");
        string DirectoryOf(BackupContainer container) => Path.Combine(blobs, container.Id.ToString(CultureInfo.InvariantCulture));
        foreach (var container in manifest.Containers)
          Directory.CreateDirectory(DirectoryOf(container));
        var volumes = manifest.Containers.SelectMany(static container => container.Volumes.Select(volume => (Container: container, Volume: volume)));
        await Parallel.ForEachAsync(volumes, new ParallelOptions { MaxDegreeOfParallelism = VolumesAtOnce, CancellationToken = token }, async (item, stop) =>
        {
          var (container, volume) = item;
          using var file = File.OpenHandle(Path.Combine(DirectoryOf(container), BlobVolume.FileName(volume.Number)), FileMode.CreateNew,
              FileAccess.Write, FileShare.None);
          foreach (var (piece, range) in container.PiecesOf(volume))
            if (!await ReadPieceAsync(source, piece, range, file, volume.Length, stop).ConfigureAwait(false))
              throw await DamagedAsync(source, name, piece, stop).ConfigureAwait(false);
          RandomAccess.FlushToDisk(file);
        }).ConfigureAwait(false);
        foreach (var container in manifest.Containers)
          files.SyncDirectory(DirectoryOf(container));
        if (manifest.Containers.Length != 0)
          files.SyncDirectory(blobs);
        await metadata.SyncAsync().ConfigureAwait(false);
      }
      files.SyncDirectory(pending);
      await CheckAsync(pending, storage).ConfigureAwait(false);
      LocalFiles.MoveDirectory(pending, directory);
      files.SyncDirectory(Path.GetDirectoryName(directory));
      return manifest.Summary;
    }
    finally
    {
      if (Directory.Exists(pending))
        Directory.Delete(pending, recursive: true);
    }
  }

  static async Task<Exception> DamagedAsync(IBackupTarget source, string backup, string name, CancellationToken token)
  {
    await ThrowIfDeletedAsync(source, backup, token).ConfigureAwait(false);
    return new InvalidDataException($"Backup '{backup}' cannot be restored: '{name}' is missing or damaged.");
  }

  // Replay captured intents and check live volume lengths before publishing the root.
  static async Task CheckAsync(string directory, BlobStorageOptions storage)
  {
    var restored = await BlobDatabase.OpenAsync(directory, storage, new ConsoleLogger()).ConfigureAwait(false);
    await using (restored.ConfigureAwait(false))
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
  }
}
