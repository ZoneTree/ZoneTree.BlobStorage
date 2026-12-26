using System.Collections.Concurrent;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Writes the extents of a container's blobs, parts and copies to its volumes. It refuses them once the container takes
/// no more changes, as no record would point at them.
/// </summary>
internal sealed class BlobVolumeWriter(BlobDatabase blobs, long container, BlobVolumeRegistry registry, Action throwIfUnfinished)
{
  // A race with another writer filling a volume costs no I/O attempt.
  const int Attempts = 3;

  readonly Lock Gate = new();
  // The volumes that are not sealed yet, by their numbers: the current one, and those that writes or commits still use.
  readonly ConcurrentDictionary<long, BlobWriterVolume> unsealed = new(concurrencyLevel: 1, capacity: 3);
  BlobWriterVolume current;

  internal long Container => container;

  /// <summary>
  /// Writes an extent and protects it, so a record can point at it. The extents of a batch, which its caller writes
  /// before one sync of the WAL, share the flush of their volume.
  /// </summary>
  internal async Task<BlobExtentLocation> AppendAsync(ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> payload, BlobVolumeHolds holds,
      CancellationToken cancellationToken, bool batched = false)
  {
    var length = header.Length + payload.Length;
    var failures = 0;
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      throwIfUnfinished();
      var volume = Current();
      if (!volume.TryReserve(length, out var offset))
      {
        Replace(volume);
        continue;
      }
      try
      {
        holds.Hold(volume);
        await volume.WriteAsync(offset, header, payload, batched, cancellationToken).ConfigureAwait(false);
        return new BlobExtentLocation(volume.Number, offset, header.Length, payload.Length);
      }
      catch (Exception error) when (error is IOException && !cancellationToken.IsCancellationRequested)
      {
        volume.Close();
        Replace(volume);
        if (++failures >= Attempts)
          throw;
        blobs.Logger.LogWarning($"Could not write volume {volume.Number} of container {container}. Retrying on another volume. {error.Message}");
      }
      finally
      {
        volume.EndWrite(offset);
      }
    }
  }

  /// <summary>
  /// Waits for the writes that a volume has under way at the call. No byte before the end it had then changes any more:
  /// each was written, or belongs to a write that failed and that no record will point at.
  /// </summary>
  internal Task SettleAsync(long number) => unsealed.TryGetValue(number, out var volume) ? volume.SettleAsync() : Task.CompletedTask;

  internal void Forget(long number) => unsealed.TryRemove(number, out _);

  internal void SealIfFragmented() => Volatile.Read(ref current)?.Close(onlyIfFragmented: true);

  BlobWriterVolume Current()
  {
    if (Volatile.Read(ref current) is { } volume)
      return volume;
    lock (Gate)
    {
      if (Volatile.Read(ref current) is { } openedByPeer)
        return openedByPeer;
      blobs.Volumes.EnsureDirectory(container);
      var record = registry.Open(blobs.Options.VolumeSize);
      var opened = new BlobWriterVolume(blobs, container, record.Number, record.Size, registry, this);
      unsealed[record.Number] = opened;
      Volatile.Write(ref current, opened);
      return opened;
    }
  }

  void Replace(BlobWriterVolume volume) => Interlocked.CompareExchange(ref current, null, volume);
}

internal sealed class BlobWriterVolume(BlobDatabase blobs, long container, long number, long size, BlobVolumeRegistry registry,
    BlobVolumeWriter writer)
{
  readonly Lock Gate = new();
  long end = BlobVolume.HeaderSize;
  bool closed;
  // One reference while filling, one per reservation and one per outstanding metadata commit.
  int references = 1;
  int writing;
  Settling settling;

  /// <summary>The writes a caller waits for: those that reserved their bytes before an end.</summary>
  sealed class Settling(long end, int writes)
  {
    internal readonly long End = end;
    internal int Writes = writes;
    internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  internal long Number => number;

  internal bool TryReserve(int length, out long offset)
  {
    var stored = BlobExtentFormat.Align(length);
    lock (Gate)
    {
      offset = end;
      if (closed)
        return false;
      if (end == BlobVolume.HeaderSize || stored <= size - end)
      {
        end += stored;
        ++writing;
        Interlocked.Increment(ref references);
        return true;
      }
      closed = true;
    }
    Release();
    return false;
  }

  internal Task WriteAsync(long offset, ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> payload, bool batched, CancellationToken cancellationToken)
      => blobs.Volumes.WriteAsync(container, number, size, offset, header, payload, batched, cancellationToken);

  // The writer adds a hold while it still owns the reservation.
  internal void Hold() => Interlocked.Increment(ref references);
  internal void Unhold() => Release();

  internal void EndWrite(long offset)
  {
    Settling settled = null;
    lock (Gate)
    {
      --writing;
      if (settling != null && offset < settling.End && --settling.Writes == 0)
        (settled, settling) = (settling, null);
    }
    settled?.Done.SetResult();
    Release();
  }

  // One backup at a time waits. A later one takes the place of one that gave up, and waits for its writes too.
  internal Task SettleAsync()
  {
    lock (Gate)
    {
      if (writing == 0)
        return Task.CompletedTask;
      settling = new Settling(end, writing);
      return settling.Done.Task;
    }
  }

  internal void Close(bool onlyIfFragmented = false)
  {
    lock (Gate)
    {
      if (closed)
        return;
      // Only the writer's own reference may remain. Reservations and pending commits
      // can still turn apparently unused bytes into live extents.
      if (onlyIfFragmented && (Volatile.Read(ref references) != 1 || registry.LiveOf(number) >= end - BlobVolume.HeaderSize))
        return;
      closed = true;
    }
    Release();
  }

  void Release()
  {
    if (Interlocked.Decrement(ref references) != 0)
      return;
    using var activity = blobs.TryEnterContainer(container);
    if (activity == null)
      return;
    blobs.Volumes.Find(container, number)?.Seal(end);
    registry.Seal(number, end);
    writer.Forget(number);
  }
}
