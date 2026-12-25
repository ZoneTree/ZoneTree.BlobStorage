namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The leases of a container's downloads. Each keeps the volumes a download
/// reads and the versions whose parts it reads until it ends, or until it runs out without being renewed. Nothing a
/// lease keeps is deleted.
/// </summary>
internal sealed class BlobDownloadLeases(TimeSpan duration)
{
  readonly Lock Gate = new();
  readonly Dictionary<Guid, Lease> Leases = [];

  sealed class Lease
  {
    internal long Expires;
    internal readonly HashSet<long> Volumes = [];
    internal readonly HashSet<Guid> Versions = [];
  }

  /// <summary>Takes or renews a lease on versions and volumes, for its duration.</summary>
  internal void Take(Guid lease, IEnumerable<Guid> versions, IEnumerable<long> volumes)
  {
    lock (Gate)
    {
      if (!Leases.TryGetValue(lease, out var held))
        Leases[lease] = held = new Lease();
      held.Expires = Environment.TickCount64 + (long)duration.TotalMilliseconds;
      held.Versions.UnionWith(versions);
      held.Volumes.UnionWith(volumes);
    }
  }

  // Backups are owned by the server and always release in finally. They cannot
  // depend on a client timer running while a large snapshot is streamed.
  internal void PinBackup(Guid lease, IEnumerable<long> volumes)
  {
    lock (Gate)
    {
      if (!Leases.TryGetValue(lease, out var held))
        Leases[lease] = held = new Lease { Expires = long.MaxValue };
      held.Volumes.UnionWith(volumes);
    }
  }

  internal void Release(Guid lease)
  {
    lock (Gate)
      Leases.Remove(lease);
  }

  /// <summary>Whether a lease keeps a volume.</summary>
  internal bool Keeps(long volume)
  {
    lock (Gate)
    {
      Expire();
      return Leases.Values.Any(lease => lease.Volumes.Contains(volume));
    }
  }

  /// <summary>Whether a lease keeps the parts of a version.</summary>
  internal bool Pins(Guid version)
  {
    lock (Gate)
    {
      Expire();
      return Leases.Values.Any(lease => lease.Versions.Contains(version));
    }
  }

  void Expire()
  {
    var now = Environment.TickCount64;
    foreach (var (id, lease) in Leases.ToArray())
    {
      if (lease.Expires < now)
        Leases.Remove(id);
    }
  }
}
