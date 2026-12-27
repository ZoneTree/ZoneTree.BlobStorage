using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BlobDownloadLease
{
  readonly RemoteBlobContainer Container;
  readonly Guid Id;
  readonly BlobLayout Layout;
  readonly HashSet<long> Volumes;
  readonly Lock VolumesGate = new();
  // The renewal of the lease, which ends as the download is disposed. A call that takes the lease is never cut off: the
  // server could still run it after the release, and the lease would come back.
  readonly BackgroundWork Work;

  internal BlobDownloadLease(RemoteBlobContainer container, Guid id, string name, BlobLayout layout)
  {
    Container = container;
    Id = id;
    Layout = layout;
    Volumes = [.. layout.Volumes];
    Work = container.Storage.Work.Child($"download of blob '{name}'");
    Work.Start("renews the download's lease", RenewAsync);
  }

  internal async Task<(BlobExtentLocation[] Extents, IReadOnlyList<long> Volumes)> PartAsync(int number,
      CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var part = await Container.CallAsync(WireBlobCalls.DownloadPart, (Id, Layout.WriteId, number), CancellationToken.None).ConfigureAwait(false);
    lock (VolumesGate)
      Volumes.UnionWith(part.Volumes);
    return part;
  }

  /// <summary>Renews the lease on the volumes and the version the download reads while it runs.</summary>
  async Task RenewAsync(CancellationToken cancellationToken)
  {
    using var timer = new PeriodicTimer(Layout.Lease / 4);
    try
    {
      while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
      {
        long[] volumes;
        lock (VolumesGate)
          volumes = [.. Volumes];
        try
        {
          await Container.CallAsync(WireBlobCalls.LeaseDownload, (Id, Layout.Parts != null ? [Layout.WriteId] : [], volumes), CancellationToken.None)
              .ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or TimeoutException)
        {
        }
      }
    }
    catch (BlobNotFoundException)
    {
      // A volume or the version the download reads went: the reads that need them fail.
    }
  }

  /// <summary>Stops renewing the lease, at once.</summary>
  internal void Cancel() => Work.Cancel();

  /// <summary>Releases the lease once its renewal ended.</summary>
  internal async Task ReleaseAsync()
  {
    await Work.StopAsync().ConfigureAwait(false);
    await ReleaseAsync(Container, Id).ConfigureAwait(false);
  }

  internal static async Task ReleaseAsync(RemoteBlobContainer container, Guid id)
  {
    try
    {
      await container.CallAsync(WireBlobCalls.ReleaseDownload, id, CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      // The lease runs out by itself.
    }
  }
}
