namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The volumes a write holds open while no record points at its extents: each from the reservation of an
/// extent's place in it until the write ends. A held volume is not sealed, so compaction, which takes only
/// sealed volumes, never retires one whose extents a record is about to point at.
/// </summary>
internal sealed class BlobVolumeHolds : IDisposable
{
  // Each writer owns its holds exclusively, including during cancellation.
  BlobWriterVolume first;
  HashSet<BlobWriterVolume> others;

  internal void Hold(BlobWriterVolume volume)
  {
    if (first == null)
      first = volume;
    else if (first == volume || !(others ??= [first]).Add(volume))
      return;
    volume.Hold();
  }

  /// <summary>Disposes the holds of many writes, null for none.</summary>
  internal static void DisposeAll(BlobVolumeHolds[] holds)
  {
    List<Exception> errors = null;
    foreach (var held in holds)
    {
      try { held?.Dispose(); }
      catch (Exception error) { (errors ??= []).Add(error); }
    }
    if (errors != null)
      throw new AggregateException(errors);
  }

  public void Dispose()
  {
    if (first == null)
      return;
    var volume = first;
    first = null;
    if (others == null)
    {
      volume.Unhold();
      return;
    }

    // A failed seal must not leave the rest of the volumes held forever.
    List<Exception> errors = null;
    foreach (var held in others)
    {
      try { held.Unhold(); }
      catch (Exception error) { (errors ??= []).Add(error); }
    }
    others = null;
    if (errors != null)
      throw new AggregateException(errors);
  }
}
