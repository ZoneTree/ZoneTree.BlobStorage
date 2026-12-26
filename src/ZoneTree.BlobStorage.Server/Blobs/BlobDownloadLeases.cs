namespace ZoneTree.BlobStorage.Server;

/// <summary>Tracks the volumes and multipart versions protected by downloads, copies and backups.</summary>
internal sealed class BlobDownloadLeases(TimeSpan duration, BlobVolumeRegistry registry)
{
  readonly Lock Gate = new();
  readonly Dictionary<Guid, Lease> Leases = [];
  readonly Dictionary<long, int> VolumePins = [];
  readonly Dictionary<Guid, int> VersionPins = [];
  // All client leases have the same lifetime. Renewal moves one node to the tail.
  readonly LinkedList<Lease> Expirations = new();

  sealed class Lease(Guid id)
  {
    internal readonly Guid Id = id;
    internal BlobActivity Activity;
    internal LinkedListNode<Lease> Deadline;
    internal long Expires;
    internal readonly HashSet<long> Volumes = [];
    internal readonly HashSet<Guid> Versions = [];
  }

  internal int Count
  {
    get { lock (Gate) return Leases.Count; }
  }

  // Server-owned leases are always released in finally and have no deadline.
  internal void Take(Guid lease, IReadOnlyList<Guid> versions, IReadOnlyList<long> volumes, bool owned = false, BlobActivity activity = null)
  {
    if (versions.Count == 0 && volumes.Count == 0)
      return;
    lock (Gate)
    {
      var now = Environment.TickCount64;
      ExpireThrough(now);
      // Validate and pin under the same gate as the maintenance claim. A
      // request can race deletion between looking up a layout and leasing it.
      for (var i = 0; i < versions.Count; i++)
        if (VersionPins.TryGetValue(versions[i], out var count) && count == 0)
          throw new BlobNotFoundException("The requested version is being reclaimed.");
      for (var i = 0; i < volumes.Count; i++)
      {
        var number = volumes[i];
        if (!registry.Contains(number) || VolumePins.TryGetValue(number, out var pins) && pins == 0)
          throw new BlobNotFoundException($"Volume {number} is no longer available.");
      }

      if (!Leases.TryGetValue(lease, out var held))
      {
        Leases.Add(lease, held = new Lease(lease) { Activity = activity });
        activity?.BeginDownload();
        if (!owned)
          held.Deadline = Expirations.AddLast(held);
      }
      else if (held.Deadline != null)
      {
        Expirations.Remove(held.Deadline);
        Expirations.AddLast(held.Deadline);
      }
      held.Expires = now + (long)duration.TotalMilliseconds;
      for (var i = 0; i < versions.Count; i++)
        Pin(held.Versions, VersionPins, versions[i]);
      for (var i = 0; i < volumes.Count; i++)
        Pin(held.Volumes, VolumePins, volumes[i]);
    }
  }

  static void Pin<T>(HashSet<T> keys, Dictionary<T, int> pins, T key)
  {
    if (keys.Add(key))
      pins[key] = pins.GetValueOrDefault(key) + 1;
  }

  static void Unpin<T>(HashSet<T> keys, Dictionary<T, int> pins)
  {
    foreach (var key in keys)
      if (--pins[key] == 0)
        pins.Remove(key);
  }

  internal void Release(Guid lease)
  {
    lock (Gate)
    {
      if (Leases.TryGetValue(lease, out var held))
        Remove(held);
    }
  }

  void Remove(Lease held)
  {
    Leases.Remove(held.Id);
    held.Activity?.End();
    if (held.Deadline != null)
      Expirations.Remove(held.Deadline);
    Unpin(held.Volumes, VolumePins);
    Unpin(held.Versions, VersionPins);
  }

  // Zero is a temporary claim by maintenance. No lease can be added between
  // the last pin check and deletion, and no lock is held during storage I/O.
  internal Removal<long>? TryRemoveVolume(long volume) => TryRemove(VolumePins, volume);

  internal Removal<Guid>? TryRemoveVersion(Guid version) => TryRemove(VersionPins, version);

  Removal<T>? TryRemove<T>(Dictionary<T, int> pins, T key)
  {
    lock (Gate)
    {
      ExpireThrough(Environment.TickCount64);
      return pins.TryAdd(key, 0) ? new Removal<T>(Gate, pins, key) : null;
    }
  }

  internal readonly struct Removal<T>(Lock gate, Dictionary<T, int> pins, T key) : IDisposable
  {
    public void Dispose()
    {
      lock (gate)
        pins.Remove(key);
    }
  }

  internal void Expire()
  {
    lock (Gate)
      ExpireThrough(Environment.TickCount64);
  }

  void ExpireThrough(long now)
  {
    while (Expirations.First is { Value: var held } && held.Expires <= now)
      Remove(held);
  }
}
