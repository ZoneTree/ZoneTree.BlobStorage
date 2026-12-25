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

  protected long Id => Core.Id;

  protected string Name => Core.Name;
}
