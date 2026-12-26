namespace ZoneTree.BlobStorage.Server;

/// <summary>An account backed by a SCRAM-SHA-256 verifier or a client certificate.</summary>
public sealed class ZoneTreeBlobUser
{
  internal ScramCredential Credential { get; }
  /// <summary>Case-sensitive account name used by container permissions.</summary>
  public string Name { get; }
  /// <summary>Whether the user may administer the server and access all containers.</summary>
  public bool IsAdmin { get; }
  /// <summary>Whether the user has an explicit grant to create containers.</summary>
  public bool CanCreate { get; }
  /// <summary>Whether the user has an explicit grant to back up the server, which reads all containers.</summary>
  public bool CanBackUp { get; }
  /// <summary>SCRAM salt for use when persisting this account.</summary>
  public ReadOnlyMemory<byte> Salt => Credential?.Salt;
  /// <summary>Iteration count used to derive this account's SCRAM credential.</summary>
  public int Iterations => Credential?.Iterations ?? 0;
  /// <summary>SCRAM verifier for client proofs. Store as sensitive account data.</summary>
  public ReadOnlyMemory<byte> StoredKey => Credential?.StoredKey;
  /// <summary>SCRAM key for server signatures. Store as sensitive account data.</summary>
  public ReadOnlyMemory<byte> ServerKey => Credential?.ServerKey;

  /// <summary>Whether login is blocked until an administrator enables this account.</summary>
  public bool IsDisabled { get; }

  // PureGate passes this server-local identity from proof validation to connection registration.
  // Never attach a proof for an old credential to a replacement account with the same name.
  internal string Identity { get; } = Guid.NewGuid().ToString("N");

  internal static string NameOf(string identity) => identity is { Length: > 32 } ? identity[32..] : null;

  /// <summary>Only a matching certificate on a VerifyFull listener can log in.</summary>
  public bool IsCertificateOnly => Name != null && Credential == null;

  // A session-only identity. A null name selects only Everyone permissions and
  // cannot match an account, even one literally named "anonymous".
  internal static ZoneTreeBlobUser Anonymous(bool canCreate) => new(canCreate);

  private ZoneTreeBlobUser(bool canCreate) => CanCreate = canCreate;

  /// <summary>Creates a certificate-only login without a password or stored private key.</summary>
  public static ZoneTreeBlobUser CreateForCertificate(string name, bool isAdmin = false, bool canCreate = false, bool canBackUp = false)
      => new(name, null, isAdmin, canCreate, canBackUp);

  internal ZoneTreeBlobUser(string name, ScramCredential credential, bool isAdmin, bool canCreate, bool canBackUp = false, bool disabled = false)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    if (name.Any(char.IsControl))
      throw new ArgumentException("Control characters in a user name.", nameof(name));
    Name = name;
    Credential = credential;
    IsAdmin = isAdmin;
    CanCreate = canCreate;
    CanBackUp = canBackUp;
    IsDisabled = disabled;
  }

  /// <summary>Derives a new login verifier using a fresh salt.</summary>
  public static ZoneTreeBlobUser Create(string name, string password, bool isAdmin = false, bool canCreate = false, bool canBackUp = false)
  {
    ArgumentException.ThrowIfNullOrEmpty(password);
    return new(name, Scram.Derive(password, Scram.NewSalt(), Scram.DefaultIterations), isAdmin, canCreate, canBackUp);
  }

  /// <summary>Loads a previously saved verifier and its grants without needing the original password.</summary>
  public static ZoneTreeBlobUser FromCredential(string name, ReadOnlySpan<byte> salt, int iterations,
      ReadOnlySpan<byte> storedKey, ReadOnlySpan<byte> serverKey, bool isAdmin = false, bool canCreate = false, bool canBackUp = false,
      bool isDisabled = false)
  {
    if (storedKey.Length != 32 || serverKey.Length != 32 || iterations < Scram.DefaultIterations || salt.IsEmpty)
      throw new ArgumentException("Invalid SCRAM-SHA-256 verifier.");
    return new(name, new ScramCredential(salt.ToArray(), iterations, storedKey.ToArray(), serverKey.ToArray()), isAdmin, canCreate, canBackUp, isDisabled);
  }
}
