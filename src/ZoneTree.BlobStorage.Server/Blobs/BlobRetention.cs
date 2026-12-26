namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// What a container deletes by itself, as the rules say that the catalog records with its settings: earlier versions
/// past a number or an age, and uploads that nobody goes on with. A container without a rule reads nothing for it.
/// </summary>
internal sealed class BlobRetention(BlobStoreCore core, BlobVersions versions, BlobUploads uploads) : BlobStorePart(core)
{
  internal Task SetAsync(BlobContainerRetention retention, CancellationToken cancellationToken)
  {
    retention?.Validate();
    return Core.ChangeSettingsAsync(settings => settings with { Retention = retention }, cancellationToken);
  }

  /// <summary>Deletes what the rules let go by a time, now for the sweeps.</summary>
  internal async Task ApplyAsync(long now, CancellationToken cancellationToken)
  {
    await versions.ExpireAsync(now, cancellationToken).ConfigureAwait(false);
    await uploads.ExpireAsync(now, cancellationToken).ConfigureAwait(false);
  }
}
