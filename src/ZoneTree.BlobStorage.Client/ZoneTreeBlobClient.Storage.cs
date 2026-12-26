using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

public sealed partial class ZoneTreeBlobClient : IBlobStorage, IAsyncDisposable
{
  /// <inheritdoc/>
  public Task<IBlobContainer> CreateContainerAsync(string name, BlobContainerOptions options = null, CancellationToken cancellationToken = default)
      => OpenAsync(WireBlobCalls.CreateContainer, WireTarget.None, Creation(name, options), cancellationToken);

  /// <inheritdoc/>
  public Task<IBlobContainer> GetContainerAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    return OpenAsync(WireBlobCalls.GetContainer, WireTarget.Named(name), default, cancellationToken);
  }

  /// <inheritdoc/>
  public Task<IBlobContainer> GetOrCreateContainerAsync(string name, BlobContainerOptions options = null, CancellationToken cancellationToken = default)
      => OpenAsync(WireBlobCalls.GetOrCreateContainer, WireTarget.None, Creation(name, options), cancellationToken);

  /// <summary>The fields that create a container with options, checked.</summary>
  static (string Name, bool ExcludedFromBackups, bool Versioning, BlobContainerQuota Quota,
      BlobContainerRetention Retention, ObjectPermissions Permissions) Creation(string name, BlobContainerOptions options)
  {
    BlobNames.ValidateContainer(name);
    options?.Quota?.Validate();
    options?.Retention?.Validate();
    options?.Permissions?.Validate();
    return (name, options?.ExcludedFromBackups == true, options?.Versioning == true, options?.Quota,
        options?.Retention, options?.Permissions);
  }

  async Task<IBlobContainer> OpenAsync<TTarget, TRequest>(WireCall<TRequest, (long Id, string Name)> call, TTarget target,
      TRequest fields, CancellationToken cancellationToken)
      where TTarget : IWireMessage
  {
    var (id, name) = await CallAsync(call, target, fields, cancellationToken).ConfigureAwait(false);
    return new RemoteBlobContainer(this, id, name);
  }

  internal async Task<RemoteBlobContainer> ContainerAsync(string name, CancellationToken cancellationToken)
      => (RemoteBlobContainer)await GetContainerAsync(name, cancellationToken).ConfigureAwait(false);

  /// <inheritdoc/>
  public Task<bool> DeleteContainerAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    return CallAsync(WireBlobCalls.DeleteContainer, WireTarget.Named(name), default, cancellationToken);
  }

  /// <inheritdoc/>
  public Task<IReadOnlyList<string>> GetContainerNamesAsync(CancellationToken cancellationToken = default)
      => CallAsync(WireBlobCalls.ListContainers, WireTarget.None, default, cancellationToken);

  /// <inheritdoc/>
  public Task<BlobContainerProperties> GetContainerPropertiesAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    return CallAsync(WireBlobCalls.ContainerProperties, WireTarget.Named(name), default, cancellationToken);
  }

  /// <inheritdoc/>
  public async Task SetContainerVersioningAsync(string name, bool enabled, CancellationToken cancellationToken = default)
  {
    var container = await ContainerAsync(name, cancellationToken).ConfigureAwait(false);
    await container.CallAsync(WireBlobCalls.SetVersioning, enabled, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public async Task SetContainerQuotaAsync(string name, BlobContainerQuota quota, CancellationToken cancellationToken = default)
  {
    quota?.Validate();
    var container = await ContainerAsync(name, cancellationToken).ConfigureAwait(false);
    await container.CallAsync(WireBlobCalls.SetQuota, quota, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public async Task SetContainerRetentionAsync(string name, BlobContainerRetention retention, CancellationToken cancellationToken = default)
  {
    retention?.Validate();
    var container = await ContainerAsync(name, cancellationToken).ConfigureAwait(false);
    await container.CallAsync(WireBlobCalls.SetRetention, retention, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public async Task<ObjectPermissions> GetContainerPermissionsAsync(string name, CancellationToken cancellationToken = default)
  {
    var container = await ContainerAsync(name, cancellationToken).ConfigureAwait(false);
    return await container.CallAsync(WireBlobCalls.GetPermissions, default, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public async Task SetContainerPermissionsAsync(string name, ObjectPermissions permissions, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(permissions);
    permissions.Validate();
    var container = await ContainerAsync(name, cancellationToken).ConfigureAwait(false);
    await container.CallAsync(WireBlobCalls.SetPermissions, permissions, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public Task<BlobServerStatistics> GetServerStatisticsAsync(CancellationToken cancellationToken = default)
      => CallAsync(WireBlobCalls.ServerStatistics, WireTarget.None, default, cancellationToken);
}
