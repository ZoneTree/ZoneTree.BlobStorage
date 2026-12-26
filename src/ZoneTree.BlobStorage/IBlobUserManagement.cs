namespace ZoneTree.BlobStorage;

/// <summary>Server grants. Container permissions are managed separately.</summary>
public sealed record BlobUserPermissions
{
  /// <summary>Administer accounts and the server, including unrestricted container access.</summary>
  public bool IsAdmin { get; init; }
  /// <summary>Create containers independently of the administrator grant.</summary>
  public bool CanCreate { get; init; }
  /// <summary>Back up the server, which reads all its containers but changes nothing. Administrators can too.</summary>
  public bool CanBackUp { get; init; }
}

/// <summary>Public account details without password or verifier material.</summary>
public sealed record BlobUserInfo(string Name, bool IsAdmin, bool CanCreate, bool IsDisabled)
{
  /// <summary>Whether this account requires a matching client certificate instead of SCRAM.</summary>
  public bool IsCertificateOnly { get; init; }
  /// <summary>Whether this account may back up the server.</summary>
  public bool CanBackUp { get; init; }
}

/// <summary>Online account administration. Remote calls require an enabled administrator.</summary>
public interface IBlobUserManagement
{
  /// <summary>Lists all accounts in case-sensitive name order, including disabled accounts.</summary>
  Task<IReadOnlyList<BlobUserInfo>> GetUsersAsync(CancellationToken cancellationToken = default);

  /// <summary>Creates an enabled account. An existing name is rejected.</summary>
  Task CreateUserAsync(string name, string password, BlobUserPermissions permissions = null, CancellationToken cancellationToken = default);

  /// <summary>Creates a passwordless login restricted to a matching certificate on VerifyFull listeners.</summary>
  Task CreateCertificateUserAsync(string name, BlobUserPermissions permissions = null, CancellationToken cancellationToken = default);

  /// <summary>Replaces the credential and revokes existing sessions. Preserves grants and disabled status.</summary>
  Task ChangePasswordAsync(string name, string password, CancellationToken cancellationToken = default);

  /// <summary>Replaces all server grants. Existing sessions use them on the next request.</summary>
  Task SetPermissionsAsync(string name, BlobUserPermissions permissions, CancellationToken cancellationToken = default);

  /// <summary>Blocks login and revokes all sessions. The last enabled administrator is protected.</summary>
  Task DisableUserAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>Allows a disabled account to sign in again.</summary>
  Task EnableUserAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>Revokes active sessions without changing the login.</summary>
  Task DisconnectUserAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>Removes the login and its explicit container grants, and revokes all sessions.</summary>
  Task DeleteUserAsync(string name, CancellationToken cancellationToken = default);
}
