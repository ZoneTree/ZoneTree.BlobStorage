using System.Buffers;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using ZoneTree.Composite;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>This server at one moment, for a backup of its own or for one that a client pulls.</summary>
internal sealed class BackupSnapshot : IBackupSnapshot
{
  readonly BlobDatabase database;
  readonly List<BackupSource> sources;
  readonly Func<BlobBackup, Task> complete;
  // The records; null if none changed, and once they were taken.
  IZoneTreeIterator<byte[], byte[]> records;
  Dictionary<SnapshotVolume, string> paths;
  int disposed;

  public SnapshotInfo Info { get; }

  BackupSnapshot(BlobDatabase database, SnapshotInfo info, List<BackupSource> sources, IZoneTreeIterator<byte[], byte[]> records, Func<BlobBackup, Task> complete)
      => (this.database, Info, this.sources, this.records, this.complete) = (database, info, sources, records, complete);

  /// <param name="database">The storage.</param>
  /// <param name="run">The run of the server.</param>
  /// <param name="known">What the backup before had.</param>
  /// <param name="complete">What to do once the backup is complete.</param>
  /// <param name="token">Stops waiting for a change of the catalog.</param>
  internal static async Task<BackupSnapshot> TakeAsync(BlobDatabase database, Guid run, KnownRecords known, Func<BlobBackup, Task> complete, CancellationToken token)
  {
    if (database.Unavailable.Count != 0)
      database.Logger.LogWarning($"The backup leaves out the unavailable containers {string.Join(", ", database.Unavailable)}.");
    List<BackupSource> sources = [];
    IZoneTreeIterator<byte[], byte[]> records = null;
    bool IsKnown(BackupSource source) => known.Run == run && known.Changes.TryGetValue(source.Id, out var changes) && changes == source.Changes;
    try
    {
      var (last, items) = await database.FreezeAsync(all =>
      {
        foreach (var item in all)
          if (!item.Excluded)
            sources.Add(new BackupSource(database.Store(item.Id)));
        if (!sources.All(IsKnown))
          records = database.Metadata.Tree.CreateIterator(IteratorType.Snapshot, contributeToTheBlockCache: false);
        foreach (var source in sources)
          source.Capture();
      }, token).ConfigureAwait(false);
      var info = new SnapshotInfo(Guid.NewGuid(), run, items.Length, BlobDatabase.EncodeCatalog(last, items),
          [.. sources.Select(source => new SnapshotContainer(source.Id, source.Changes, source.Blobs, IsKnown(source)))]);
      return new(database, info, sources, records, complete);
    }
    catch
    {
      records?.Dispose();
      foreach (var source in sources)
        source.Dispose();
      throw;
    }
  }

  public async IAsyncEnumerable<RecordStep> ReadRecordsAsync(BackupUpload upload, [EnumeratorCancellation] CancellationToken token)
  {
    await Task.CompletedTask.ConfigureAwait(false);
    foreach (var step in ReadRecords(hash => upload.Contains(BackupNames.Chunk(hash))))
    {
      token.ThrowIfCancellationRequested();
      yield return step;
    }
  }

  /// <summary>Reads the records, and lets the metadata delete what its merges replaced as soon as they are read.</summary>
  /// <param name="isStored">Whether the location has the chunk with a hash, whose rows it then does not need.</param>
  internal IEnumerable<RecordStep> ReadRecords(Func<byte[], bool> isStored)
  {
    if (Info.Contents.All(static container => container.IsKnown))
      yield break;
    // Whoever takes them reads them alone, also while the snapshot ends.
    using var rows = Interlocked.Exchange(ref records, null) ?? throw new InvalidOperationException("The records of the backup were read already.");
    var chunk = new ArrayBufferWriter<byte>(256 * 1024);
    foreach (var container in Info.Contents)
    {
      if (container.IsKnown)
        continue;
      var bytes = 0L;
      var prefix = CompositeKey.Create(container.Id);
      rows.Seek(prefix);
      while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(prefix))
      {
        // The backup copies the volume bytes that recovery records repeat.
        if (BlobKeys.KindOf(rows.CurrentKey.AsSpan(prefix.Length)) == BlobKeys.Recovery)
          continue;
        var start = chunk.WrittenCount;
        RecordChunks.AppendRow(chunk, rows.CurrentKey.AsSpan(prefix.Length), rows.CurrentValue);
        var length = chunk.WrittenCount - start;
        bytes += length;
        if (RecordChunks.EndsAfter(rows.CurrentKey.AsSpan(prefix.Length), length, chunk.WrittenCount))
          yield return Cut();
      }
      if (chunk.WrittenCount != 0)
        yield return Cut();
      yield return new(container.Id, null, Bytes: bytes);

      RecordStep Cut()
      {
        var hash = SHA256.HashData(chunk.WrittenSpan);
        var step = new RecordStep(container.Id, hash, isStored(hash) ? null : chunk.WrittenSpan.ToArray());
        chunk.ResetWrittenCount();
        return step;
      }
    }
  }

  public async Task<IReadOnlyList<SnapshotVolume>> ReadVolumesAsync(CancellationToken token)
  {
    Dictionary<SnapshotVolume, string> found = [];
    foreach (var source in sources)
      foreach (var (number, length, reached) in source.Files)
      {
        // Writes from before the snapshot can still fill gaps between the bytes it needs. A piece never changes.
        await source.Store.Core.Writer.SettleAsync(number).WaitAsync(token).ConfigureAwait(false);
        var path = Path.Combine(database.Volumes.DirectoryOf(source.Id), BlobVolume.FileName(number));
        if (Measure(path, length, reached) is { } file)
          found.Add(new(source.Id, number, file.Identity, file.Length), path);
      }
    Volatile.Write(ref paths, found);
    return [.. found.Keys];
  }

  public Task<Stream> OpenPieceAsync(SnapshotVolume volume, VolumePiece piece, CancellationToken token) => Task.FromResult<Stream>(OpenPiece(volume, piece));

  internal ReadOnlyStream OpenPiece(SnapshotVolume volume, VolumePiece piece)
  {
    if (Volatile.Read(ref paths)?.TryGetValue(volume, out var path) != true || piece.Start < 0 || piece.End <= piece.Start || piece.End > volume.Length)
      throw new InvalidOperationException("The backup has no such piece.");
    return new VolumePieces.Source(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
        BackupNames.Piece(volume, piece), piece);
  }

  /// <summary>
  /// The bytes to take of a volume, and what tells it from another with its number: a power loss can undo the record of
  /// a new volume, and the next one then takes its number. Null for a volume that has no bytes.
  /// </summary>
  static (long Length, ulong Identity)? Measure(string path, long length, long reached)
  {
    try
    {
      using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      // A write that failed at the end of a volume can leave its file shorter than the volume says.
      length = Math.Min(length, RandomAccess.GetLength(file));
      if (length < reached)
        throw new IOException($"The volume '{path}' is shorter than the blobs in it.");
      var header = new byte[Math.Min(length, BlobVolume.HeaderSize)];
      if (header.Length == 0)
        return null;
      for (var read = 0; read < header.Length;)
        read += RandomAccess.Read(file, header.AsSpan(read), read) is var count and > 0 ? count : throw new EndOfStreamException(path);
      return (length, XxHash3.HashToUInt64(header));
    }
    catch (Exception error) when (reached <= BlobVolume.HeaderSize && error is FileNotFoundException or DirectoryNotFoundException)
    {
      return null;
    }
  }

  public Task CompleteAsync(BlobBackup backup) => complete(backup);

  internal void Dispose()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    Interlocked.Exchange(ref records, null)?.Dispose();
    foreach (var source in sources)
      source.Dispose();
  }

  public ValueTask DisposeAsync()
  {
    Dispose();
    return ValueTask.CompletedTask;
  }
}
