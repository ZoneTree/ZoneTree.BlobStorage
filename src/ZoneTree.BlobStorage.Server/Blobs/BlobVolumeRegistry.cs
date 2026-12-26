using System.Collections.Concurrent;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobVolumeRegistry(BlobRecords records, string container)
{
  // Only opening and forgetting volumes change membership. Each volume owns its
  // live count and publishes its state only after the metadata write.
  readonly ConcurrentDictionary<long, Entry> Volumes = new(concurrencyLevel: 1, capacity: 3);
  long last;

  sealed class Entry(BlobVolumeRecord record)
  {
    // Startup sets it for a volume whose record it rebuilds, which nothing knows the end of but its file.
    internal bool Rebuilt { get; init; }
    internal volatile BlobVolumeRecord Record = record;

    // Retirement competes with the first reference in the same atomic word.
    // Once claimed, even a writer holding an old Entry cannot resurrect it.
    const long Retired = -1;
    long live = record.State == BlobVolumeState.Retired ? Retired : 0;
    long reached;

    internal long Live => Math.Max(0, Volatile.Read(ref live));
    internal long Reached => Volatile.Read(ref reached);

    internal bool TryRetire() => Interlocked.CompareExchange(ref live, Retired, 0) == 0;
    internal void CancelRetirement() => Volatile.Write(ref live, 0);

    // The existing reference already excludes retirement during a release.
    internal void Unaccount(long length)
    {
      if (Interlocked.Add(ref live, -length) < 0)
        throw new InvalidOperationException($"Volume {Record.Number} released more bytes than it held.");
    }

    internal bool TryAccount(long length, long end)
    {
      var current = Volatile.Read(ref live);
      while (current >= 0 && length <= long.MaxValue - current)
      {
        var observed = Interlocked.CompareExchange(ref live, current + length, current);
        if (observed == current)
        {
          Reach(end);
          return true;
        }
        current = observed;
      }
      return false;
    }

    void Reach(long end)
    {
      var current = Reached;
      while (end > current)
      {
        var observed = Interlocked.CompareExchange(ref reached, end, current);
        if (observed == current)
          return;
        current = observed;
      }
    }
  }

  // Startup loads the volumes before accepting requests.
  internal void Load(BlobVolumeRecord record)
  {
    Volumes[record.Number] = new Entry(record);
    last = Math.Max(last, record.Number);
  }

  /// <summary>
  /// Loads a volume whose record is damaged or gone, as one its writer left open. Startup then seals it at the end of
  /// its file, which writes its record again.
  /// </summary>
  internal void Rebuild(long number, long size)
  {
    Volumes[number] = new Entry(new BlobVolumeRecord(number, BlobVolumeState.Open, size, -1, 0)) { Rebuilt = true };
    last = Math.Max(last, number);
  }

  internal bool IsRebuilt(long number) => Volumes.TryGetValue(number, out var entry) && entry.Rebuilt;

  /// <summary>Whether a loaded volume can hold bytes that records use.</summary>
  internal bool CanHold(long number) => Find(number) is { State: not BlobVolumeState.Retired };

  /// <summary>Counts in the bytes of the loaded volumes that records use.</summary>
  internal void LoadUse(BlobTotals.VolumeUse[] uses)
  {
    foreach (var use in uses)
      Volumes[use.Number].TryAccount(use.Live, use.Reached);
  }

  internal BlobTotals.VolumeUse[] Uses()
      => Volumes.Where(pair => pair.Value.Live != 0).Select(pair => new BlobTotals.VolumeUse(pair.Key, pair.Value.Live, pair.Value.Reached)).ToArray();

  internal void Account(ReadOnlySpan<BlobExtentLocation> extents) => Adjust(extents, adding: true);

  internal void Unaccount(ReadOnlySpan<BlobExtentLocation> extents) => Adjust(extents, adding: false);

  // A positive reference prevents retirement. Undo earlier references if a later volume has retired.
  void Adjust(ReadOnlySpan<BlobExtentLocation> extents, bool adding)
  {
    for (var start = 0; start < extents.Length;)
    {
      var first = extents[start];
      var length = first.StoredLength;
      var end = first.Offset + length;
      var next = start + 1;
      while (next < extents.Length && extents[next].Volume == first.Volume)
      {
        var extent = extents[next++];
        length += extent.StoredLength;
        end = Math.Max(end, extent.Offset + extent.StoredLength);
      }
      Volumes.TryGetValue(first.Volume, out var entry);
      if (!adding)
        entry?.Unaccount(length);
      else if (entry == null || !entry.TryAccount(length, end))
      {
        Unaccount(extents[..start]);
        throw new InvalidOperationException(
            $"Volume {first.Volume} of container '{container}' cannot accept new references.");
      }
      start = next;
    }
  }

  internal (BlobVolumeRecord Record, long Live)[] Snapshot()
  {
    // Capture membership before sorting. Retirement claims only an empty volume.
    var result = Volumes.ToArray().Select(pair =>
        (Record: pair.Value.Record, Live: pair.Value.Live)).ToArray();
    Array.Sort(result, static (a, b) => a.Record.Number.CompareTo(b.Record.Number));
    return result;
  }

  internal BlobVolumeRecord Find(long number) => Volumes.TryGetValue(number, out var entry) ? entry.Record : null;

  internal bool Contains(long number) => Volumes.ContainsKey(number);

  internal long LiveOf(long number) => Volumes.TryGetValue(number, out var entry) ? entry.Live : 0;

  internal long ReachedOf(long number) => Volumes.TryGetValue(number, out var entry) ? entry.Reached : 0;

  internal long StoredBytes()
  {
    long total = 0;
    foreach (var (_, entry) in Volumes)
    {
      var record = entry.Record;
      if (record.State != BlobVolumeState.Retired)
        total += record.State == BlobVolumeState.Open ? entry.Reached : record.StoredSize;
    }
    return total;
  }

  /// <summary>The bytes the volumes take on disk, retired ones too until their files go, and those of them that nothing uses.</summary>
  internal (long Stored, long Unused) Space()
  {
    var (stored, unused) = (0L, 0L);
    foreach (var (_, entry) in Volumes)
    {
      var record = entry.Record;
      var size = record.State == BlobVolumeState.Open ? entry.Reached : record.StoredSize;
      stored += size;
      // The header is no waste until the volume goes.
      unused += Math.Max(0, size - entry.Live - (record.State == BlobVolumeState.Retired ? 0 : BlobVolume.HeaderSize));
    }
    return (stored, unused);
  }

  internal BlobVolumeRecord Open(long size)
  {
    var record = new BlobVolumeRecord(Interlocked.Increment(ref last), BlobVolumeState.Open, size, -1, 0);
    records.Upsert(BlobKeys.OfVolume(record.Number), record.Encode());
    Volumes[record.Number] = new Entry(record);
    return record;
  }

  // Only startup or the writer dropping the last reference can seal a volume.
  // Retirement cannot start until this publishes the sealed record.
  internal void Seal(long number, long end)
  {
    var entry = Volumes[number];
    if (entry.Record.State != BlobVolumeState.Open)
      throw new InvalidOperationException($"Volume {number} of container '{container}' is already closed.");
    var sealedRecord = entry.Record with { State = BlobVolumeState.Sealed, End = end };
    records.Upsert(BlobKeys.OfVolume(number), sealedRecord.Encode());
    entry.Record = sealedRecord;
  }

  internal BlobVolumeRecord Retire(long number)
  {
    if (!Volumes.TryGetValue(number, out var entry) || entry.Record.State != BlobVolumeState.Sealed || !entry.TryRetire())
      return null;
    try
    {
      var retired = entry.Record with { State = BlobVolumeState.Retired, RetiredTicks = DateTime.UtcNow.Ticks };
      records.Upsert(BlobKeys.OfVolume(number), retired.Encode());
      entry.Record = retired;
      return retired;
    }
    catch
    {
      entry.CancelRetirement();
      throw;
    }
  }

  internal void Remove(long number)
  {
    if (Find(number)?.State != BlobVolumeState.Retired)
      throw new InvalidOperationException($"Volume {number} of container '{container}' must retire before removal.");
    records.Delete(BlobKeys.OfVolume(number));
    Volumes.TryRemove(number, out _);
  }
}
