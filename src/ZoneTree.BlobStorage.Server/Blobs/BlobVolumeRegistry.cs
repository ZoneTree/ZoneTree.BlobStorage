using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobVolumeRegistry(BlobRecords records, string container)
{
  readonly Lock Gate = new();
  // The changes of the records, each with its write, one at a time.
  readonly AsyncGate Writes = new();
  readonly Dictionary<long, Entry> Volumes = [];
  // What a scan of the records counted, until every volume's record was read.
  readonly Dictionary<long, (long Live, long Reached)> Counted = [];
  long next = 1;

  /// <summary>A volume as the registry knows it.</summary>
  sealed class Entry(BlobVolumeRecord record)
  {
    internal BlobVolumeRecord Record = record;
    internal long Live;
    internal long Reached;
  }

  /// <summary>Takes a volume's record from a scan of the records.</summary>
  internal void Load(BlobVolumeRecord record)
  {
    lock (Gate)
    {
      Volumes[record.Number] = new Entry(record);
      next = Math.Max(next, record.Number + 1);
    }
  }

  /// <summary>Counts the extents a blob or part holds, from a scan of the records.</summary>
  internal void LoadUse(IEnumerable<BlobExtentLocation> extents)
  {
    lock (Gate)
    {
      foreach (var extent in extents)
      {
        var (live, reached) = Counted.GetValueOrDefault(extent.Volume);
        Counted[extent.Volume] = (live + extent.StoredLength, Math.Max(reached, extent.Offset + extent.StoredLength));
      }
    }
  }

  /// <summary>Ends a scan of the records, and returns the volumes blobs or parts are in that the records do not hold.</summary>
  internal long[] EndLoad()
  {
    lock (Gate)
    {
      var missing = new List<long>();
      foreach (var (number, (live, reached)) in Counted)
      {
        if (Volumes.TryGetValue(number, out var entry))
        {
          entry.Live = live;
          entry.Reached = reached;
        }
        else
          missing.Add(number);
      }
      Counted.Clear();
      return [.. missing];
    }
  }

  /// <summary>Counts extents in or out of the bytes their volumes' blobs and parts use; counting in needs volumes that are not retired.</summary>
  /// <exception cref="InvalidOperationException">A volume is retired, or the records hold no such volume.</exception>
  internal void Account(IReadOnlyList<BlobExtentLocation> extents, int sign, bool requireUsable)
  {
    lock (Gate)
    {
      if (requireUsable)
      {
        foreach (var extent in extents)
        {
          if (!Volumes.TryGetValue(extent.Volume, out var entry) || entry.Record.State == BlobVolumeState.Retired)
            throw new InvalidOperationException(
                $"Volume {extent.Volume} of container '{container}' was retired before the write committed; the upload can be made again.");
        }
      }
      foreach (var extent in extents)
      {
        if (!Volumes.TryGetValue(extent.Volume, out var entry))
          continue;
        entry.Live += sign * extent.StoredLength;
        if (sign > 0)
          entry.Reached = Math.Max(entry.Reached, extent.Offset + extent.StoredLength);
      }
    }
  }

  /// <summary>The volumes, in number order, with the bytes blobs and parts use of each.</summary>
  internal (BlobVolumeRecord Record, long Live)[] Snapshot()
  {
    lock (Gate)
      return Volumes.Values.OrderBy(entry => entry.Record.Number).Select(entry => (entry.Record, entry.Live)).ToArray();
  }

  /// <summary>A volume's record; null if the records hold none.</summary>
  internal BlobVolumeRecord Find(long number)
  {
    lock (Gate)
      return Volumes.TryGetValue(number, out var entry) ? entry.Record : null;
  }

  internal bool Contains(long number)
  {
    lock (Gate)
      return Volumes.ContainsKey(number);
  }

  internal long LiveOf(long number)
  {
    lock (Gate)
      return Volumes.TryGetValue(number, out var entry) ? entry.Live : 0;
  }

  internal long ReachedOf(long number)
  {
    lock (Gate)
      return Volumes.TryGetValue(number, out var entry) ? entry.Reached : 0;
  }
  /// <summary>The bytes the volumes that are not retired take, each copy counted: an open one as far as its records reach.</summary>
  internal long StoredBytes()
  {
    lock (Gate)
      return Volumes.Values.Where(entry => entry.Record.State != BlobVolumeState.Retired)
          .Sum(entry => (entry.Record.State == BlobVolumeState.Open ? entry.Reached : entry.Record.StoredSize));
  }

  internal async Task<BlobVolumeRecord> OpenAsync(long size)
  {
    using (await Writes.EnterAsync().ConfigureAwait(false))
    {
      BlobVolumeRecord record;
      lock (Gate)
      {
        record = new BlobVolumeRecord(next++, BlobVolumeState.Open, size, -1, 0);
        Volumes[record.Number] = new Entry(record);
      }
      try
      {
        await records.UpsertValueAsync(BlobKeys.OfVolume(record.Number), record.Encode()).ConfigureAwait(false);
      }
      catch
      {
        lock (Gate)
          Volumes.Remove(record.Number);
        throw;
      }
      return record;
    }
  }

  /// <summary>Changes a volume's record; a change that returns null leaves it as it is. Returns the record it wrote, or null.</summary>
  internal async Task<BlobVolumeRecord> ChangeAsync(long number, Func<BlobVolumeRecord, BlobVolumeRecord> change)
  {
    using (await Writes.EnterAsync().ConfigureAwait(false))
    {
      BlobVolumeRecord changed;
      lock (Gate)
      {
        if (!Volumes.TryGetValue(number, out var entry))
          return null;
        changed = change(entry.Record);
        if (changed == null)
          return null;
        entry.Record = changed;
      }
      await records.UpsertValueAsync(BlobKeys.OfVolume(number), changed.Encode()).ConfigureAwait(false);
      return changed;
    }
  }

  /// <summary>Retires a sealed volume no blob or part uses any more; null if one does, or it is not sealed.</summary>
  internal async Task<BlobVolumeRecord> RetireAsync(long number)
  {
    using (await Writes.EnterAsync().ConfigureAwait(false))
    {
      BlobVolumeRecord retired;
      lock (Gate)
      {
        if (!Volumes.TryGetValue(number, out var entry) || entry.Record.State != BlobVolumeState.Sealed || entry.Live != 0)
          return null;
        // A write that commits from here on finds the volume retired, and fails rather than point at it.
        retired = entry.Record with { State = BlobVolumeState.Retired, RetiredTicks = DateTime.UtcNow.Ticks };
        entry.Record = retired;
      }
      await records.UpsertValueAsync(BlobKeys.OfVolume(number), retired.Encode()).ConfigureAwait(false);
      return retired;
    }
  }
  /// <summary>Forgets a retired volume whose file was deleted, with its record.</summary>
  internal async Task RemoveAsync(long number)
  {
    using (await Writes.EnterAsync().ConfigureAwait(false))
    {
      lock (Gate)
        Volumes.Remove(number);
      await records.DeleteKeyAsync(BlobKeys.OfVolume(number)).ConfigureAwait(false);
    }
  }
}
