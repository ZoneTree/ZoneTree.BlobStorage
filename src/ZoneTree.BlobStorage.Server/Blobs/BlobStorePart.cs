namespace ZoneTree.BlobStorage.Server;

/// <summary>A part of a container's store, with one concern of its own, on the core every part shares.</summary>
internal abstract class BlobStorePart(BlobStoreCore core)
{
  protected BlobStoreCore Core { get; } = core;

  protected BlobRecords Records => Core.Records;

  protected BlobVolumeRegistry Volumes => Core.Volumes;

  protected BlobDownloadLeases Leases => Core.Leases;

  protected BlobCounts Counts => Core.Counts;

  protected BlobDatabase Blobs => Core.Blobs;

  protected BlobStorageOptions Options => Core.Options;

  // Only ordinary blob mutations follow the acknowledgement policy. Reclamation
  // must always sync before discarding bytes an older record could reference.
  protected Task SyncIfFullAsync(CancellationToken token) =>
      Options.Synchronous == SynchronousMode.Full ? Records.SyncWalAsync(token) : Task.CompletedTask;

  protected long Id => Core.Id;

  protected string Name => Core.Name;
}
