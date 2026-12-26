namespace ZoneTree.BlobStorage.Server;

public sealed partial class ZoneTreeBlobServer : IBlobUserManagement
{
  /// <inheritdoc/>
  public Task<IReadOnlyList<BlobUserInfo>> GetUsersAsync(CancellationToken cancellationToken = default)
      => users.ListAsync(null, cancellationToken);

  Task ChangeAsync(UserChange change, CancellationToken token) => users.ChangeAsync(null, change, token);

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
