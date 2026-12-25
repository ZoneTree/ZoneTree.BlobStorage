namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The volumes a write holds open while no record points at its extents: each from the reservation of an
/// extent's place in it until the write ends. A held volume is not sealed, so compaction, which takes only
/// sealed volumes, never retires one whose extents a record is about to point at.
/// </summary>
internal sealed class BlobVolumeHolds : IDisposable
{
  readonly HashSet<BlobWriterVolume> Held = [];
  bool released;

  /// <summary>Holds a volume an extent of the write went to, while the write's reservation keeps it open.</summary>
  internal void Hold(BlobWriterVolume volume)
  {
    lock (Held)
    {
      if (!released && Held.Add(volume))
        volume.Hold();
    }
  }

  /// <summary>Ends the write's holds.</summary>
  public void Dispose()
  {
    BlobWriterVolume[] held;
    lock (Held)
    {
      released = true;
      held = [.. Held];
      Held.Clear();
    }
    foreach (var volume in held)
      volume.Unhold();
  }
}
