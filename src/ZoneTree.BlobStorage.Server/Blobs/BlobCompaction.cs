using System.Buffers;
using ZoneTree.BlobStorage.Protocol;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobCompaction(BlobStoreCore core) : BlobStorePart(core)
{
  const long CompactionBatch = 64L * 1024 * 1024;
  // The bytes compaction reads at once while it looks for extents.
  const int ScanWindow = 1024 * 1024;

  internal async Task CompactAsync(double threshold, CancellationToken cancellationToken)
  {
    if (!await Core.EnterRoundAsync(cancellationToken).ConfigureAwait(false))
      return;
    try
    {
      foreach (var (record, live) in Volumes.Snapshot())
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (Core.IsDeleted)
          return;
        if (record.State != BlobVolumeState.Sealed || live > (1 - threshold) * record.StoredSize)
          continue;
        if (live > 0)
          await MoveAsync(record, cancellationToken).ConfigureAwait(false);
        if (!await RetireAsync(record.Number, cancellationToken).ConfigureAwait(false) && !Core.IsDeleted)
          Blobs.Logger.LogWarning($"Volume {record.Number} of container '{Name}' holds {Volumes.LiveOf(record.Number)} bytes of blobs after compaction.");
      }
    }
    finally
    {
      Core.ExitRound();
    }
  }

  /// <summary>Retires a sealed volume that no record points at any more; false if one does.</summary>
  async Task<bool> RetireAsync(long number, CancellationToken cancellationToken)
  {
    if (await Volumes.RetireAsync(number).ConfigureAwait(false) == null)
      return false;
    await Records.SyncWalAsync(cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// Copies the extents that blobs and parts use out of a sealed volume, and points their records at the copies. A
  /// walk over the volume's extents finds them; the records find the ones that bytes of writes that did not
  /// complete hid from the walk.
  /// </summary>
  async Task MoveAsync(BlobVolumeRecord volume, CancellationToken cancellationToken)
  {
    using var holds = new BlobVolumeHolds();
    var batch = new MoveBatch(holds);
    await WalkAsync(volume, batch, cancellationToken).ConfigureAwait(false);
    await PointAsync(batch, cancellationToken).ConfigureAwait(false);
    if (Volumes.LiveOf(volume.Number) > 0 && !Core.IsDeleted)
    {
      await MoveByRecordsAsync(volume, batch, cancellationToken).ConfigureAwait(false);
      await PointAsync(batch, cancellationToken).ConfigureAwait(false);
    }
  }

  Task<int> ReadVolumeAsync(BlobVolumeRecord volume, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
      => Blobs.Volumes.ReadAsync(Id, volume.Number, offset, buffer, cancellationToken);

  async Task WalkAsync(BlobVolumeRecord volume, MoveBatch batch, CancellationToken cancellationToken)
  {
    var window = ArrayPool<byte>.Shared.Rent(ScanWindow);
    try
    {
      var end = volume.StoredSize;
      var windowStart = 0L;
      var windowLength = 0;
      for (var position = (long)BlobVolume.HeaderSize; position + BlobExtentFormat.Alignment <= end;)
      {
        if (Core.IsDeleted)
          return;
        if (position + BlobExtentFormat.MaximumHeaderLength > windowStart + windowLength && windowStart + windowLength < end)
        {
          windowStart = position;
          windowLength = await ReadVolumeAsync(volume, position, window.AsMemory(0, (int)Math.Min(ScanWindow, end - position)), cancellationToken)
              .ConfigureAwait(false);
          if (windowLength == 0)
            return;
        }
        var at = (int)(position - windowStart);
        if (at >= windowLength)
          return;
        if (!BlobExtentFormat.TryRead(window.AsSpan(at, windowLength - at), out var header) || position + header.Length + header.PayloadLength > end)
        {
          // Bytes of a write that did not complete: the next extent starts at a later multiple of eight.
          position += BlobExtentFormat.Alignment;
          continue;
        }
        var key = BlobExtentFormat.KeyOf(window.AsSpan(at), header);
        var location = new BlobExtentLocation(volume.Number, position, header.Length, header.PayloadLength);
        if (UserOf(key, header, location) is { } user)
          await AddAsync(batch, volume, user, header, location, cancellationToken).ConfigureAwait(false);
        position += header.StoredLength;
      }
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(window);
    }
  }

  /// <summary>Copies the extents in a volume that the records of blobs and parts point at.</summary>
  async Task MoveByRecordsAsync(BlobVolumeRecord volume, MoveBatch batch, CancellationToken cancellationToken)
  {
    // The key of each record that uses an extent, which its move points at the copy; none for a part's extent.
    var used = new List<(byte[] Key, int Index, BlobExtentLocation Location, Guid WriteId)>();
    var names = new Dictionary<Guid, byte[]>();
    using (var iterator = Records.Storage.CreateIterator(IteratorType.NoRefresh, includeDeletedRecords: false, contributeToTheBlockCache: false))
    {
      while (iterator.Next())
      {
        var key = iterator.CurrentKey;
        try
        {
          var kind = BlobKeys.KindOf(key);
          if (kind is BlobKeys.Blob or BlobKeys.Stage or BlobKeys.Version)
          {
            var record = BlobRecord.Decode(key, iterator.CurrentValue);
            if (record.HasPartRecords)
              names[record.WriteId] = record.ExtentKeyUnder(key);
            for (var index = 0; index < (record.Extents?.Length ?? 0); ++index)
            {
              if (record.Extents[index].Volume == volume.Number)
                used.Add((key, index, record.Extents[index], record.WriteId));
            }
          }
          else if (kind == BlobKeys.Part)
          {
            var (writeId, number) = BlobKeys.ParsePart(key);
            var part = BlobPartRecord.Decode(key, iterator.CurrentValue);
            for (var index = 0; index < part.Extents.Length; ++index)
            {
              if (part.Extents[index].Volume == volume.Number)
                used.Add((null, BlobExtentFormat.PartIndex(number, index), part.Extents[index], writeId));
            }
          }
          else if (kind == BlobKeys.Upload)
          {
            var writeId = BlobKeys.ParseUpload(key);
            names[writeId] = BlobUploadRecord.Decode(key, iterator.CurrentValue).TargetOf(writeId);
          }
        }
        catch (BlobCorruptionException)
        {
          // A record that cannot be read names no upload; the store's load reported it.
        }
      }
    }
    foreach (var (key, index, location, writeId) in used)
    {
      if (Core.IsDeleted)
        return;
      var bytes = new byte[location.HeaderLength];
      var read = await ReadVolumeAsync(volume, location.Offset, bytes, cancellationToken).ConfigureAwait(false);
      if (read != bytes.Length || !BlobExtentFormat.TryRead(bytes, out var header) || header.WriteId != writeId || header.Index != index ||
          header.PayloadLength != location.PayloadLength)
      {
        Blobs.Logger.LogError(
            $"The header of extent {index} of version {BlobKeys.UploadId(writeId)} in volume {volume.Number} of container '{Name}' fails its checksum.");
        continue;
      }
      await AddAsync(batch, volume, key ?? names.GetValueOrDefault(writeId) ?? BlobExtentFormat.KeyOf(bytes, header), header, location,
          cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>Copies an extent, and points the records at the batch's copies once it holds enough.</summary>
  async Task AddAsync(MoveBatch batch, BlobVolumeRecord volume, byte[] key, ExtentHeader header, BlobExtentLocation location,
      CancellationToken cancellationToken)
  {
    batch.Moves.Add(await CopyAsync(batch, volume, key, header, location, cancellationToken).ConfigureAwait(false));
    batch.Bytes += location.StoredLength;
    if (batch.Bytes >= CompactionBatch)
      await PointAsync(batch, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The copies compaction made that the records do not point at, and the holds that keep their volume open.</summary>
  sealed class MoveBatch(BlobVolumeHolds holds)
  {
    internal readonly BlobVolumeHolds Holds = holds;
    internal readonly List<Move> Moves = [];
    internal long Bytes;
  }

  /// <summary>
  /// The key of the record that uses an extent in this place: the blob under the key the extent names, or one of its
  /// earlier versions, or for a part's extent the key it names; null if none uses it. A record that moved to another
  /// blob's key since its extents were written is found by the records instead.
  /// </summary>
  byte[] UserOf(byte[] key, in ExtentHeader header, BlobExtentLocation location)
  {
    try
    {
      if (BlobExtentFormat.IsPartIndex(header.Index))
      {
        var (part, extent) = BlobExtentFormat.SplitPartIndex(header.Index);
        var partKey = BlobKeys.OfPart(header.WriteId, part);
        if (!Records.TryGet(partKey, out var value))
          return null;
        var record = BlobPartRecord.Decode(partKey, value);
        return extent < record.Extents.Length && record.Extents[extent] == location ? key : null;
      }
      if (!BlobKeys.IsBlobKey(key))
        return null;
      if (Uses(Core.Find(key), header, location))
        return key;
      return BlobKeys.KindOf(key) == BlobKeys.Blob ? EarlierUserOf(BlobKeys.NameOf(key), header, location) : null;
    }
    catch (BlobCorruptionException)
    {
      return null;
    }
  }

  static bool Uses(BlobRecord record, in ExtentHeader header, BlobExtentLocation location)
      => record?.WriteId == header.WriteId && record.Extents != null && header.Index < record.Extents.Length &&
          record.Extents[header.Index] == location;

  /// <summary>The key of the earlier version of a blob that uses an extent in this place; null if none does.</summary>
  byte[] EarlierUserOf(string name, in ExtentHeader header, BlobExtentLocation location)
  {
    var versions = BlobKeys.VersionsOf(name);
    using var iterator = Records.Storage.CreateIterator(IteratorType.NoRefresh, includeDeletedRecords: false, contributeToTheBlockCache: false);
    iterator.Seek(versions.Lower);
    while (iterator.Next())
    {
      var key = iterator.CurrentKey;
      if (!versions.Contains(key))
        break;
      if (BlobKeys.ParseVersion(key).WriteId == header.WriteId)
        return Uses(BlobRecord.Decode(key, iterator.CurrentValue), header, location) ? key : null;
    }
    return null;
  }

  async Task<Move> CopyAsync(MoveBatch batch, BlobVolumeRecord volume, byte[] key, ExtentHeader header, BlobExtentLocation location,
      CancellationToken cancellationToken)
  {
    var length = header.Length + (int)header.PayloadLength;
    var extent = new byte[length];
    var read = await ReadVolumeAsync(volume, location.Offset, extent, cancellationToken).ConfigureAwait(false);
    if (read != length)
      throw new BlobCorruptionException($"Volume {volume.Number} of container '{Name}' ends inside an extent of the {BlobKeys.Describe(key)}.");
    for (var block = 0; block < BlobExtentFormat.Blocks(header.PayloadLength); ++block)
    {
      var start = header.Length + block * BlobExtentFormat.BlockSize;
      if (!BlobExtentFormat.BlockMatches(extent, header, block, extent.AsSpan(start, Math.Min(BlobExtentFormat.BlockSize, length - start))))
      {
        Blobs.Logger.LogError($"Block {block} of extent {header.Index} of the {BlobKeys.Describe(key)} in container '{Name}' fails its checksum.");
        break;
      }
    }
    var copy = await Core.Writer.AppendAsync(extent[..header.Length], extent.AsMemory(header.Length), batch.Holds,
        cancellationToken).ConfigureAwait(false);
    return new Move(key, header.WriteId, header.Index, location, copy);
  }

  /// <summary>Points the records that still use the extents at their copies, which are durable in their new volume.</summary>
  async Task PointAsync(MoveBatch batch, CancellationToken cancellationToken)
  {
    var moves = batch.Moves.ToArray();
    batch.Moves.Clear();
    batch.Bytes = 0;
    if (moves.Length == 0)
      return;
    foreach (var move in moves)
    {
      if (BlobExtentFormat.IsPartIndex(move.Index))
        await PointPartAsync(move).ConfigureAwait(false);
      else
        await PointBlobAsync(move).ConfigureAwait(false);
    }
    await Records.SyncWalAsync(cancellationToken).ConfigureAwait(false);
  }

  async Task PointBlobAsync(Move move)
  {
    using (await Core.LockKeyAsync(move.Key).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var record = Core.FindReplaced(move.Key, out _);
      if (record?.WriteId != move.WriteId || record.Extents == null || move.Index >= record.Extents.Length || record.Extents[move.Index] != move.From)
        return;
      await Core.ApplyAsync(new BlobChanges().Put(move.Key, record.WithExtent(move.Index, move.To))).ConfigureAwait(false);
    }
  }

  async Task PointPartAsync(Move move)
  {
    var (number, index) = BlobExtentFormat.SplitPartIndex(move.Index);
    var key = BlobKeys.OfPart(move.WriteId, number);
    using (await Core.LockAsync(BlobKeys.UploadId(move.WriteId)).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      if (!Records.TryGet(key, out var value))
        return;
      var part = BlobPartRecord.Decode(key, value);
      if (index >= part.Extents.Length || part.Extents[index] != move.From)
        return;
      await Core.ApplyAsync(new BlobChanges().Put(key, part.WithExtent(index, move.To))).ConfigureAwait(false);
    }
  }

  /// <summary>An extent copied out of a volume: the key of the record that uses it, or of the blob its part belongs to, and its two places.</summary>
  readonly record struct Move(byte[] Key, Guid WriteId, int Index, BlobExtentLocation From, BlobExtentLocation To);
}
