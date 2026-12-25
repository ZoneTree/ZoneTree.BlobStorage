namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A container's quota: the bounds on what it holds, which the catalog records with its settings. The core admits
/// each change of the records exactly as it applies, and checks the change a write plans before the write stores its
/// bytes.
/// </summary>
internal sealed class BlobQuotas(BlobStoreCore core) : BlobStorePart(core)
{
  /// <summary>The container's quota; null for none.</summary>
  internal BlobContainerQuota Quota => Core.Settings.Quota;

  internal Task SetAsync(BlobContainerQuota quota, CancellationToken cancellationToken)
  {
    quota?.Validate();
    var bounded = quota is { MaximumBytes: null, MaximumBlobs: null } ? null : quota;
    return Core.ChangeSettingsAsync(settings => settings with { Quota = bounded }, cancellationToken);
  }
}
