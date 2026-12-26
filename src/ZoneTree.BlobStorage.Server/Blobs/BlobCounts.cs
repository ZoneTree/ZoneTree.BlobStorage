using System.Collections.Concurrent;

namespace ZoneTree.BlobStorage.Server;

/// <summary>What a change of a container's records adds to what its quota bounds: bytes and blobs, either less than zero.</summary>
internal readonly record struct BlobUsage(long Bytes, long Blobs)
{
  internal BlobUsage Add(long bytes, long blobs) => new(Bytes + bytes, Blobs + blobs);
}

/// <summary>
/// Tracks named and staged blobs, retained versions, pending upload parts, inline bytes
/// and traffic since startup. Quota checks include concurrent writes that have reserved
/// capacity but have yet to update the counts.
/// </summary>
internal sealed class BlobCounts(BlobStoreCore core)
{
  // Reserve growth before publishing records. A single atomic pair keeps multipart
  // completion, renames and online quota changes independent of statistics updates.
  sealed record Totals(long Bytes, long Blobs);
  Totals charged = new(0, 0);
  // The bytes of the parts of each upload that has not ended.
  readonly ConcurrentDictionary<Guid, long> PendingParts = new();
  long blobs;
  long bytes;
  long versions;
  long versionBytes;
  long uploadBytes;
  long inlineBytes;
  long bytesWritten;
  long bytesRead;
  long uploads;
  long downloads;
  long deletes;

  /// <summary>The bytes the records hold themselves, which the stored bytes count with the volumes'.</summary>
  internal long InlineBytes => Interlocked.Read(ref inlineBytes);

  /// <summary>Starts from what the records add up to, before the container takes requests.</summary>
  internal void Load(BlobTotals totals)
  {
    (blobs, bytes, versions, versionBytes, inlineBytes) = totals.Used;
    foreach (var (writeId, pending) in totals.Uploads)
      AddPending(writeId, pending);
    charged = new(bytes + versionBytes + uploadBytes, blobs);
  }

  /// <summary>What the records add up to while no operation changes them, for the volumes' use, the orphans and the damaged records the store gives.</summary>
  internal BlobTotals Save(BlobTotals.VolumeUse[] volumes, Guid[] orphans, byte[][] damaged)
      => new(new(blobs, bytes, versions, versionBytes, inlineBytes), volumes, PendingParts.Select(part => (part.Key, part.Value)).ToArray(), orphans, damaged);

  /// <summary>Counts a version in under a key: a blob for a blob's or a staged blob's key, an earlier version for one's.</summary>
  internal void Add(ReadOnlySpan<byte> key, BlobRecord record) => Count(key, record, 1);

  /// <summary>Counts a version out under a key.</summary>
  internal void Remove(ReadOnlySpan<byte> key, BlobRecord record) => Count(key, record, -1);

  void Count(ReadOnlySpan<byte> key, BlobRecord record, int sign)
  {
    if (BlobKeys.KindOf(key) == BlobKeys.Version)
    {
      Interlocked.Add(ref versions, sign);
      Interlocked.Add(ref versionBytes, sign * record.Size);
    }
    else
    {
      Interlocked.Add(ref blobs, sign);
      Interlocked.Add(ref bytes, sign * record.Size);
    }
    if (record.IsInline)
      Interlocked.Add(ref inlineBytes, sign * record.Bytes.Length);
  }

  /// <summary>The bytes of the parts of an upload that has not ended.</summary>
  internal long PendingOf(Guid writeId) => PendingParts.GetValueOrDefault(writeId);

  /// <summary>Counts bytes of an upload's parts in or out, as parts of it are recorded, replaced or deleted.</summary>
  internal void AddPending(Guid writeId, long size)
  {
    PendingParts.AddOrUpdate(writeId, static (_, added) => added, static (_, held, added) => held + added, size);
    Interlocked.Add(ref uploadBytes, size);
  }

  /// <summary>Counts out the parts of an upload that ended: they become its blob's, or go.</summary>
  internal void EndPending(Guid writeId)
  {
    if (PendingParts.TryRemove(writeId, out var size))
      Interlocked.Add(ref uploadBytes, -size);
  }

  internal void ThrowUnlessRoom(BlobUsage change, BlobContainerQuota quota)
      => Check(Volatile.Read(ref charged), change.Bytes, change.Blobs, quota);

  void Check(Totals current, long extraBytes, long extraBlobs, BlobContainerQuota quota)
  {
    if (extraBytes > 0 && quota?.MaximumBytes is long bytesLimit && extraBytes > bytesLimit - current.Bytes)
      throw new BlobQuotaExceededException(
          $"Container '{core.Name}' holds {current.Bytes} of the {bytesLimit} bytes its quota allows. The write needs {extraBytes} more.");
    if (extraBlobs > 0 && quota?.MaximumBlobs is long blobsLimit && extraBlobs > blobsLimit - current.Blobs)
      throw new BlobQuotaExceededException($"Container '{core.Name}' holds {current.Blobs} of the {blobsLimit} blobs its quota allows.");
  }

  internal void Reserve(BlobUsage change)
      => Adjust(Math.Max(change.Bytes, 0), Math.Max(change.Blobs, 0));

  // Space released by a change becomes available only when the change commits.
  // On failure return exactly the growth reserved above instead.
  internal void Settle(BlobUsage change, bool committed)
  {
    if (committed)
      Adjust(Math.Min(change.Bytes, 0), Math.Min(change.Blobs, 0));
    else
      Adjust(-Math.Max(change.Bytes, 0), -Math.Max(change.Blobs, 0));
  }

  void Adjust(long deltaBytes, long deltaBlobs)
  {
    if (deltaBytes == 0 && deltaBlobs == 0)
      return;
    var current = Volatile.Read(ref charged);
    while (true)
    {
      // Read the current bounds on every attempt. Unlimited writes also reserve
      // growth so enabling a quota sees all previously admitted writes.
      if (deltaBytes > 0 || deltaBlobs > 0)
        Check(current, deltaBytes, deltaBlobs, core.Settings.Quota);
      var next = new Totals(checked(current.Bytes + deltaBytes), checked(current.Blobs + deltaBlobs));
      var observed = Interlocked.CompareExchange(ref charged, next, current);
      if (ReferenceEquals(observed, current))
        return;
      current = observed;
    }
  }

  /// <summary>Counts an upload, an append or a copy of bytes.</summary>
  internal void Uploaded(long size)
  {
    Interlocked.Increment(ref uploads);
    Interlocked.Add(ref bytesWritten, size);
  }

  /// <summary>Counts downloads of bytes, one unless a batch counts its blobs together.</summary>
  internal void Downloaded(long size, int count = 1)
  {
    Interlocked.Add(ref downloads, count);
    Interlocked.Add(ref bytesRead, size);
  }

  internal void Deleted() => Interlocked.Increment(ref deletes);

  internal BlobTraffic Traffic => new(Interlocked.Read(ref uploads), Interlocked.Read(ref downloads), Interlocked.Read(ref deletes),
      Interlocked.Read(ref bytesWritten), Interlocked.Read(ref bytesRead));

  internal BlobContainerStatistics Statistics(string container, long volumeBytes)
      => new(container, Interlocked.Read(ref blobs), Interlocked.Read(ref bytes), volumeBytes + InlineBytes,
          Interlocked.Read(ref bytesWritten), Interlocked.Read(ref bytesRead), Interlocked.Read(ref uploads),
          Interlocked.Read(ref downloads), Interlocked.Read(ref deletes), Interlocked.Read(ref versions), Interlocked.Read(ref versionBytes),
          Interlocked.Read(ref uploadBytes));
}
