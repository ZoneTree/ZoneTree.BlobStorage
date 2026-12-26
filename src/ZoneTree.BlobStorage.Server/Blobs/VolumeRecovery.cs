using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A small extent can be published as soon as the shared WAL holds its bytes.
/// The WAL orders the recovery copy before any reference and its deletion after
/// the volume flush. Larger writes and backpressure use the direct flush path.
/// </summary>
internal sealed class VolumeRecovery(BlobDatabase database)
{
  const int MaxPendingBytes = 32 * 1024 * 1024;
  readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  long pending = 1; // One owner until shutdown, plus the bytes of outstanding copies.
  volatile bool failed;

  internal bool TryLog(BlobVolume volume, long offset, ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> payload, FlushCoalescer flusher)
  {
    if (payload.Length is 0 or > BlobExtentFormat.BlockSize || database.Options.Synchronous == SynchronousMode.Full || failed)
      return false;
    var length = header.Length + payload.Length;
    if (Interlocked.Add(ref pending, length) > MaxPendingBytes + 1)
    {
      Release(length);
      return false;
    }

    BlobContainerStore.Lease? lease = null;
    var acquired = false;
    try
    {
      var store = database.Store(volume.ContainerId);
      lease = store.Acquire();
      acquired = volume.TryAcquire();
      if (!acquired)
        throw new IOException("Cannot protect a retiring volume.");
      var key = BlobKeys.OfRecovery(volume.Number, offset);
      byte[] copy = [.. header.Span, .. payload.Span];
      store.Core.Records.Upsert(key, copy);
      _ = FlushAsync(flusher, volume, lease.Value, store.Core.Records, key, length);
      return true;
    }
    catch
    {
      Finish(acquired ? volume : null, lease, length);
      throw;
    }
  }

  async Task FlushAsync(FlushCoalescer flusher, BlobVolume volume, BlobContainerStore.Lease lease,
      BlobRecords records, byte[] key, int length)
  {
    try
    {
      await flusher.FlushAsync(length, deferred: true).ConfigureAwait(false);
      records.Delete(key);
    }
    catch (Exception error)
    {
      // Retain the recovery copy and stop admitting deferred writes on this server.
      failed = true;
      database.Logger.LogError($"Volume {volume.Path} needs recovery. Switching to direct flushes. {error}");
    }
    finally
    {
      Finish(volume, lease, length);
    }
  }

  void Finish(BlobVolume volume, BlobContainerStore.Lease? lease, int length)
  {
    try { volume?.Release(); }
    finally
    {
      lease?.Dispose();
      Release(length);
    }
  }

  void Release(int length)
  {
    if (Interlocked.Add(ref pending, -length) == 0)
      drained.TrySetResult();
  }

  // The host drains handlers and maintenance before closing the database.
  internal Task DrainAsync()
  {
    Release(1);
    return drained.Task;
  }

  // On startup offsets are immutable. Replaying a copy twice is safe, including
  // a crash after the file flush and before its deletion reached the shared WAL.
  internal void Replay(BlobContainerStore store)
  {
    var core = store.Core;
    using var cursor = core.Records.CreateIterator();
    cursor.Seek(BlobKeys.EveryRecovery.Lower);
    List<byte[]> completed = [];
    VolumeFile file = null;
    long current = 0;
    try
    {
      while (cursor.Next() && BlobKeys.EveryRecovery.Contains(cursor.CurrentKey))
      {
        var key = cursor.CurrentKey;
        var (number, offset) = BlobKeys.ParseRecovery(key);
        var bytes = cursor.CurrentValue;
        if (number <= 0 || offset < BlobVolume.HeaderSize || offset != BlobExtentFormat.Align(offset) ||
            !BlobExtentFormat.TryRead(bytes, out var extent) ||
            extent.PayloadLength is <= 0 or > BlobExtentFormat.BlockSize ||
            bytes.Length != extent.Length + extent.PayloadLength ||
            !BlobExtentFormat.BlockMatches(bytes, extent, 0, bytes.AsSpan(extent.Length)))
          throw new InvalidDataException($"Invalid recovery copy for volume {number} in '{store.Name}'.");

        // A write can be abandoned before the blob record is published.
        if (offset <= core.Volumes.ReachedOf(number) - bytes.Length)
        {
          if (current != number)
          {
            file?.Flush();
            file?.Dispose();
            var path = Path.Combine(database.Volumes.DirectoryOf(store.Id), BlobVolume.FileName(number));
            file = VolumeFile.Open(database.FileStreamProvider, path, create: false);
            current = number;
          }
          file.WriteAt(offset, bytes);
        }
        completed.Add(key);
      }
      file?.Flush();
    }
    finally { file?.Dispose(); }
    foreach (var key in completed)
      core.Records.Delete(key);
  }
}
