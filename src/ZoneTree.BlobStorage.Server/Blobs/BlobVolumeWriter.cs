using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobVolumeWriter(BlobDatabase blobs, long container, BlobVolumeRegistry registry)
{
  // The volumes a write tries before it fails.
  const int Attempts = 3;

  readonly Lock Gate = new();
  BlobWriterVolume current;
  TaskCompletionSource<BlobWriterVolume> opening;

  internal long Container => container;

  internal async Task<BlobExtentLocation> AppendAsync(byte[] header, ReadOnlyMemory<byte> payload, BlobVolumeHolds holds,
      CancellationToken cancellationToken)
  {
    var length = header.Length + payload.Length;
    for (var attempt = 1; ; ++attempt)
    {
      var volume = await CurrentAsync(cancellationToken).ConfigureAwait(false);
      if (!volume.TryReserve(length, out var offset))
      {
        Replace(volume);
        continue;
      }
      holds.Hold(volume);
      try
      {
        await volume.WriteAsync(offset, header, payload, cancellationToken).ConfigureAwait(false);
        return new BlobExtentLocation(volume.Number, offset, header.Length, payload.Length);
      }
      catch (Exception error) when (error is IOException && !cancellationToken.IsCancellationRequested)
      {
        blobs.Logger.LogWarning(
            $"Could not write volume {volume.Number} of container {container}; it writes the next: {error.Message}");
        volume.Close();
        Replace(volume);
        if (attempt == Attempts)
          throw;
      }
      finally
      {
        volume.EndWrite();
      }
    }
  }

  Task<BlobWriterVolume> CurrentAsync(CancellationToken cancellationToken)
  {
    TaskCompletionSource<BlobWriterVolume> started = null;
    Task<BlobWriterVolume> waiting;
    lock (Gate)
    {
      if (current is { IsFilling: true })
        return Task.FromResult(current);
      if (opening == null)
        opening = started = new TaskCompletionSource<BlobWriterVolume>(TaskCreationOptions.RunContinuationsAsynchronously);
      waiting = opening.Task;
    }
    if (started != null)
      _ = OpenAsync(started);
    return waiting.WaitAsync(cancellationToken);
  }

  async Task OpenAsync(TaskCompletionSource<BlobWriterVolume> opened)
  {
    try
    {
      var record = await registry.OpenAsync(blobs.Options.VolumeSize).ConfigureAwait(false);
      var volume = new BlobWriterVolume(blobs, container, record.Number, record.Size, registry);
      lock (Gate)
      {
        current = volume;
        opening = null;
      }
      opened.SetResult(volume);
    }
    catch (Exception error)
    {
      lock (Gate)
        opening = null;
      opened.SetException(error);
    }
  }

  /// <summary>Stops filling a volume that closed, so the next write opens another.</summary>
  void Replace(BlobWriterVolume volume)
  {
    lock (Gate)
    {
      if (ReferenceEquals(current, volume))
        current = null;
    }
  }

}

internal sealed class BlobWriterVolume(BlobDatabase blobs, long container, long number, long size, BlobVolumeRegistry registry)
{
  enum State
  {
    Filling,
    Closed,
    Sealing
  }

  readonly Lock Gate = new();
  long end = BlobVolume.HeaderSize;
  int writes;
  int holds;
  State state;

  internal long Container => container;

  internal long Number => number;

  internal bool IsFilling
  {
    get
    {
      lock (Gate)
        return state == State.Filling;
    }
  }

  /// <summary>Reserves the place of an extent; false once the volume is closed, or full, which closes it.</summary>
  internal bool TryReserve(int length, out long offset)
  {
    var stored = BlobExtentFormat.Align(length);
    long reserved = 0;
    var taken = false;
    Change(() =>
    {
      if (state != State.Filling)
        return;
      if (end + stored > size && end > BlobVolume.HeaderSize)
      {
        state = State.Closed;
        return;
      }
      reserved = end;
      end += stored;
      ++writes;
      taken = true;
    });
    offset = reserved;
    return taken;
  }

  /// <summary>Writes and flushes an extent to its local volume.</summary>
  internal async Task WriteAsync(long offset, byte[] header, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    await blobs.Volumes.WriteAsync(container, number, size, offset, header, payload, cancellationToken).ConfigureAwait(false);
    await blobs.Volumes.FlushAsync(container, number).ConfigureAwait(false);
  }

  internal void Hold() => Change(() => ++holds);

  internal void Unhold() => Change(() => --holds);

  internal void EndWrite() => Change(() => --writes);

  /// <summary>Takes no more writes: the volume is sealed once no write holds it.</summary>
  internal void Close() => Change(() =>
  {
    if (state == State.Filling)
      state = State.Closed;
  });

  /// <summary>Changes the volume under its lock, then starts its seal if it is closed and nothing holds it any more.</summary>
  void Change(Action change)
  {
    lock (Gate)
    {
      change();
      if (state != State.Closed || writes != 0 || holds != 0)
        return;
      state = State.Sealing;
    }
    using var activity = blobs.TryEnterContainer(container);
    if (activity == null)
      return;
    blobs.Volumes.Find(container, number)?.Seal(end);
    registry.ChangeAsync(number, record => record with { State = BlobVolumeState.Sealed, End = end })
        .GetAwaiter().GetResult();
  }
}
