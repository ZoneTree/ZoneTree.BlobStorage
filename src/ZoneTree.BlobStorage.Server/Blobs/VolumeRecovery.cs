using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A small extent can be published as soon as the shared WAL holds its bytes.
/// The WAL orders the recovery copy before any reference and its deletion after
/// the volume flush. Larger writes and backpressure use the direct flush path.
/// In full mode the sync that acknowledges the write covers the copy too.
/// </summary>
internal sealed class VolumeRecovery(BlobDatabase database)
{
  const int BlockSize = BlobExtentFormat.BlockSize;
  internal const int MaxPayload = 8 * BlockSize;
  const int MaxPendingBytes = 32 * 1024 * 1024;

  // In full mode writers wait for the disk to take the copies. Once this many bytes
  // are pending, a medium write waits longer for its copy than for a shared flush.
  const int MaxPendingBytesOfMediumFullWrites = 4 * 1024 * 1024;
  readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  long pending = 1; // One owner until shutdown, plus the bytes of outstanding copies.
  volatile bool failed;

  internal bool TryLog(BlobVolume volume, long offset, ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> payload, FlushCoalescer flusher)
  {
    if (payload.Length is 0 or > MaxPayload || failed)
      return false;
    // Keep medium writes on the direct path until this volume actually
    // experiences slow flushes. Reconsider after each completed batch.
    if (payload.Length > BlockSize && !flusher.Slow)
      return false;
    var blocks = BlobExtentFormat.Blocks(payload.Length);
    var length = blocks * header.Length + payload.Length;
    var limit = payload.Length > BlockSize && database.Options.Synchronous == SynchronousMode.Full
        ? MaxPendingBytesOfMediumFullWrites : MaxPendingBytes;
    if (Interlocked.Add(ref pending, length) > limit + 1)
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
      // Each block carries its own copy of the extent header. A crash can
      // leave any suffix of the deletes, and each remaining block replays alone.
      var keys = new byte[blocks][];
      var values = new byte[blocks][];
      for (var i = 0; i < blocks; ++i)
      {
        var count = Math.Min(BlockSize, payload.Length - i * BlockSize);
        keys[i] = BlobKeys.OfRecovery(volume.Number, offset, i);
        values[i] = [.. header.Span, .. payload.Span.Slice(i * BlockSize, count)];
      }
      var records = store.Core.Records;
      if (blocks == 1)
        records.Upsert(keys[0], values[0]);
      else
        records.UpsertMany(keys, values);
      _ = FlushAsync(flusher, volume, lease.Value, records, keys, length);
      return true;
    }
    catch
    {
      Finish(acquired ? volume : null, lease, length);
      throw;
    }
  }

  async Task FlushAsync(FlushCoalescer flusher, BlobVolume volume, BlobContainerStore.Lease lease,
      BlobRecords records, byte[][] keys, int length)
  {
    try
    {
      await flusher.FlushAsync(length, deferred: true).ConfigureAwait(false);
      if (keys.Length == 1)
        records.Delete(keys[0]);
      else
        records.DeleteMany(keys);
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
        var (number, offset, block) = BlobKeys.ParseRecovery(key);
        var bytes = cursor.CurrentValue;
        if (number <= 0 || offset < BlobVolume.HeaderSize || offset != BlobExtentFormat.Align(offset) ||
            !BlobExtentFormat.TryRead(bytes, out var extent) ||
            extent.PayloadLength is <= 0 or > MaxPayload ||
            block < 0 || block >= BlobExtentFormat.Blocks(extent.PayloadLength) ||
            bytes.Length != extent.Length + Math.Min(BlockSize, extent.PayloadLength - block * BlockSize) ||
            !BlobExtentFormat.BlockMatches(bytes, extent, block, bytes.AsSpan(extent.Length)))
        {
          // The volume may still have the bytes. If not, a read of them fails its checksum.
          database.Logger.LogError($"A recovery copy for volume {number} of container '{store.Name}' is damaged. It is skipped.");
          completed.Add(key.ToArray());
          continue;
        }

        // A write can be abandoned before the blob record is published. A damaged record may have published any.
        if (core.Damage.HoldsVolumes || core.Volumes.IsRebuilt(number) || offset <= core.Volumes.ReachedOf(number) - extent.StoredLength)
        {
          if (database.Volumes.FileLength(store.Id, number) == 0)
          {
            database.Logger.LogError($"Volume {number} of container '{store.Name}' has no file to recover. Its recovery copy stays.");
            continue;
          }
          if (current != number)
          {
            file?.Flush();
            file?.Dispose();
            var path = Path.Combine(database.Volumes.DirectoryOf(store.Id), BlobVolume.FileName(number));
            file = VolumeFile.Open(database.FileStreamProvider, path, create: false);
            current = number;
          }
          if (block == 0)
            file.WriteAt(offset, bytes);
          else
            file.WriteAt(offset + extent.Length + block * BlockSize, bytes.AsSpan(extent.Length));
        }
        completed.Add(key.ToArray());
      }
      file?.Flush();
    }
    finally { file?.Dispose(); }
    foreach (var key in completed)
      core.Records.Delete(key);
  }
}
