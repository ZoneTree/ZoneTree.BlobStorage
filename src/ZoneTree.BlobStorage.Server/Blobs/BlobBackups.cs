namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobBackups(BlobStoreCore core) : BlobStorePart(core)
{
  /// <summary>
  /// Keeps, under a lease, every volume the container's records may point at now that a backup generation begins:
  /// those not retired, whose files stay while the generation copies them, as a download's lease keeps them.
  /// Returns them, with the next volume's number then.
  /// </summary>
  internal (long[] Volumes, long Next) KeepVolumes(Guid lease)
  {
    var volumes = Volumes.Snapshot();
    var kept = volumes.Where(volume => volume.Record.State != BlobVolumeState.Retired).Select(volume => volume.Record.Number).ToArray();
    Leases.Take(lease, [], kept);
    return (kept, volumes.Length == 0 ? 1 : volumes[^1].Record.Number + 1);
  }

  /// <summary>Renews a backup's lease on the volumes it keeps.</summary>
  internal void RenewLease(Guid lease, IEnumerable<long> volumes) => Leases.Take(lease, [], volumes);

  internal void ReleaseLease(Guid lease) => Leases.Release(lease);

  internal IReadOnlyList<(long Number, long Length)> VolumesToBackUp(IReadOnlySet<long> kept, long next)
  {
    var copied = new List<(long, long)>();
    foreach (var (record, _) in Volumes.Snapshot())
    {
      if (record.Number < next && !kept.Contains(record.Number))
        continue;
      var length = record.State == BlobVolumeState.Open || record.End <= 0 ? Volumes.ReachedOf(record.Number) : record.End;
      if (length > BlobVolume.HeaderSize)
        copied.Add((record.Number, length));
    }
    return copied;
  }
}
