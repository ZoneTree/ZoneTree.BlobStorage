using System.Collections.Concurrent;

namespace ZoneTree.BlobStorage.Server;

/// <summary>What a change of a container's records adds to what its quota bounds: bytes and blobs, either less than zero.</summary>
internal readonly record struct BlobUsage(long Bytes, long Blobs)
{
  internal BlobUsage Add(long bytes, long blobs) => new(Bytes + bytes, Blobs + blobs);
}

/// <summary>
/// What a container's store counts: its blobs and their bytes, staged and linked ones among them, its earlier versions
/// and their bytes, the bytes of the parts of its uploads that have not ended, the bytes its records hold themselves,
/// and its traffic since the store opened. Records count in and out as their changes apply, by the kind of their key,
/// so no operation counts by hand. The counts admit each change that adds to what the container's quota bounds,
/// exactly, however many changes apply at once.
/// </summary>
internal sealed class BlobCounts
{
  // Admissions take turns: each checks what the counts hold and the changes admitted that have not counted yet.
  readonly Lock AdmissionGate = new();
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
  // What the changes admitted and not counted yet add.
  long admittedBytes;
  long admittedBlobs;

  /// <summary>The bytes the records hold themselves, which the stored bytes count with the volumes'.</summary>
  internal long InlineBytes => Interlocked.Read(ref inlineBytes);

  /// <summary>What the container's quota bounds, as the counts hold it.</summary>
  internal BlobUsage Usage
      => new(Interlocked.Read(ref bytes) + Interlocked.Read(ref versionBytes) + Interlocked.Read(ref uploadBytes), Interlocked.Read(ref blobs));

  /// <summary>Counts a version in under a key: a blob for a blob's or a staged blob's key, an earlier version for one's.</summary>
  internal void Add(byte[] key, BlobRecord record) => Count(key, record, 1);

  /// <summary>Counts a version out under a key.</summary>
  internal void Remove(byte[] key, BlobRecord record) => Count(key, record, -1);

  void Count(byte[] key, BlobRecord record, int sign)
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
    PendingParts.AddOrUpdate(writeId, size, (_, held) => held + size);
    Interlocked.Add(ref uploadBytes, size);
  }

  /// <summary>Counts out the parts of an upload that ended: they become its blob's, or go.</summary>
  internal void EndPending(Guid writeId)
  {
    if (PendingParts.TryRemove(writeId, out var size))
      Interlocked.Add(ref uploadBytes, -size);
  }

  /// <summary>
  /// Admits a change that adds to what the container's quota bounds, while it applies: what the counts hold, the
  /// changes admitted before that have not counted yet, and the change stay within each bound the change adds to. A
  /// change that adds nothing to a bound, and one of a container with no quota, is admitted as it is. Disposing the
  /// admission once the change counted, or failed, lets its share go.
  /// </summary>
  /// <exception cref="BlobQuotaExceededException">The change would take the container past a bound.</exception>
  internal Admission Admit(BlobUsage change, BlobContainerQuota quota, string container)
  {
    var bytesBound = change.Bytes > 0 ? quota?.MaximumBytes : null;
    var blobsBound = change.Blobs > 0 ? quota?.MaximumBlobs : null;
    if (bytesBound == null && blobsBound == null)
      return Admission.None;
    // Only what the change adds is held for it: what it frees counts once it applied.
    var held = new BlobUsage(Math.Max(0, change.Bytes), Math.Max(0, change.Blobs));
    lock (AdmissionGate)
    {
      var usage = Usage;
      var holding = usage.Bytes + admittedBytes;
      if (holding + change.Bytes > bytesBound)
        throw new BlobQuotaExceededException(
            $"Container '{container}' holds {holding} of the {bytesBound} bytes its quota allows; the write needs {change.Bytes} more.");
      var counted = usage.Blobs + admittedBlobs;
      if (counted + change.Blobs > blobsBound)
        throw new BlobQuotaExceededException($"Container '{container}' holds {counted} of the {blobsBound} blobs its quota allows.");
      admittedBytes += held.Bytes;
      admittedBlobs += held.Blobs;
    }
    return new Admission(this, held);
  }

  /// <summary>
  /// Checks, before the bytes of a write are stored, that the container has room for what the write adds as the
  /// counts hold it now, so a write its quota refuses stores nothing; the change's admission decides.
  /// </summary>
  /// <exception cref="BlobQuotaExceededException">The write would take the container past a bound.</exception>
  internal void ThrowUnlessRoom(BlobUsage change, BlobContainerQuota quota, string container)
  {
    using var admission = Admit(change, quota, container);
  }

  /// <summary>
  /// Counts an applied change and lets its admission go, at once for every admission, so none sees part of a change
  /// counted, as a version gone from the blobs and not yet among the earlier versions.
  /// </summary>
  internal void Settle(Admission admission, Action count)
  {
    lock (AdmissionGate)
    {
      count();
      admission.ReleaseHeld();
    }
  }

  /// <summary>A change's share of the quota while it applies, which goes as the change counts, or as it is disposed.</summary>
  internal sealed class Admission(BlobCounts counts, BlobUsage held) : IDisposable
  {
    /// <summary>The admission of a change that adds nothing a bound counts, which holds no share.</summary>
    internal static Admission None { get; } = new(null, new BlobUsage(0, 0));

    bool released;

    /// <summary>Lets the share go; called under the counts' gate.</summary>
    internal void ReleaseHeld()
    {
      if (counts == null || released)
        return;
      released = true;
      counts.admittedBytes -= held.Bytes;
      counts.admittedBlobs -= held.Blobs;
    }

    public void Dispose()
    {
      if (counts == null)
        return;
      lock (counts.AdmissionGate)
        ReleaseHeld();
    }
  }

  /// <summary>Counts an upload, an append or a copy of bytes.</summary>
  internal void Uploaded(long size)
  {
    Interlocked.Increment(ref uploads);
    Interlocked.Add(ref bytesWritten, size);
  }

  /// <summary>Counts a download of bytes.</summary>
  internal void Downloaded(long size)
  {
    Interlocked.Increment(ref downloads);
    Interlocked.Add(ref bytesRead, size);
  }

  internal void Deleted() => Interlocked.Increment(ref deletes);

  internal BlobContainerStatistics Statistics(string container, long volumeBytes)
      => new(container, Interlocked.Read(ref blobs), Interlocked.Read(ref bytes), volumeBytes + InlineBytes,
          Interlocked.Read(ref bytesWritten), Interlocked.Read(ref bytesRead), Interlocked.Read(ref uploads),
          Interlocked.Read(ref downloads), Interlocked.Read(ref deletes), Interlocked.Read(ref versions), Interlocked.Read(ref versionBytes),
          Interlocked.Read(ref uploadBytes));
}
