using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

public sealed partial class ZoneTreeBlobClient : IBlobUserManagement
{
  /// <inheritdoc/>
  public Task<IReadOnlyList<BlobUserInfo>> GetUsersAsync(CancellationToken cancellationToken = default)
      => CallAsync(WireUsers.List, WireTarget.None, default, cancellationToken);

  async Task ChangeAsync(UserChange change, CancellationToken token)
  {
    if (await CallAsync(WireUsers.Change, WireTarget.None, change, token).ConfigureAwait(false))
      await Peer.CloseGracefullyAsync().ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public Task CreateUserAsync(string name, string password, BlobUserPermissions permissions = null, CancellationToken cancellationToken = default)
      => ChangeAsync(UserChange.WithPassword(UserAction.Create, name, password, permissions ?? new()), cancellationToken);

  /// <inheritdoc/>
  public Task CreateCertificateUserAsync(string name, BlobUserPermissions permissions = null, CancellationToken cancellationToken = default)
      => ChangeAsync(new(UserAction.CreateCertificate, name, permissions ?? new()), cancellationToken);

  /// <inheritdoc/>
  public Task ChangePasswordAsync(string name, string password, CancellationToken cancellationToken = default)
      => ChangeAsync(UserChange.WithPassword(UserAction.Password, name, password), cancellationToken);

  /// <inheritdoc/>
  public Task SetPermissionsAsync(string name, BlobUserPermissions permissions, CancellationToken cancellationToken = default)
      => ChangeAsync(new(UserAction.Permissions, name, permissions ?? throw new ArgumentNullException(nameof(permissions))), cancellationToken);

  /// <inheritdoc/>
  public Task DisableUserAsync(string name, CancellationToken cancellationToken = default)
      => ChangeAsync(new(UserAction.Disable, name), cancellationToken);

  /// <inheritdoc/>
  public Task EnableUserAsync(string name, CancellationToken cancellationToken = default)
      => ChangeAsync(new(UserAction.Enable, name), cancellationToken);

  /// <inheritdoc/>
  public Task DisconnectUserAsync(string name, CancellationToken cancellationToken = default)
      => ChangeAsync(new(UserAction.Disconnect, name), cancellationToken);

  /// <inheritdoc/>
  public Task DeleteUserAsync(string name, CancellationToken cancellationToken = default)
      => ChangeAsync(new(UserAction.Delete, name), cancellationToken);
}
