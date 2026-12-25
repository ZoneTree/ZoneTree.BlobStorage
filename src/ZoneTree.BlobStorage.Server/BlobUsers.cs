namespace ZoneTree.BlobStorage.Server;

/// <summary>A login backed by a SCRAM-SHA-256 verifier.</summary>
public sealed class ZoneTreeBlobUser
{
  internal ScramCredential Credential { get; }
  /// <summary>Case-sensitive account name used by container permissions.</summary>
  public string Name { get; }
  /// <summary>Whether the user may administer the server and access all containers.</summary>
  public bool IsAdmin { get; }
  /// <summary>Whether the user has an explicit grant to create containers.</summary>
  public bool CanCreate { get; }
  /// <summary>SCRAM salt for use when persisting this account.</summary>
  public ReadOnlyMemory<byte> Salt => Credential.Salt;
  /// <summary>Iteration count used to derive this account's SCRAM credential.</summary>
  public int Iterations => Credential.Iterations;
  /// <summary>SCRAM verifier for client proofs. Store as sensitive account data.</summary>
  public ReadOnlyMemory<byte> StoredKey => Credential.StoredKey;
  /// <summary>SCRAM key for server signatures. Store as sensitive account data.</summary>
  public ReadOnlyMemory<byte> ServerKey => Credential.ServerKey;

  ZoneTreeBlobUser(string name, ScramCredential credential, bool isAdmin, bool canCreate)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    if (name.Any(char.IsControl))
      throw new ArgumentException("Control characters in a user name.", nameof(name));
    Name = name;
    Credential = credential;
    IsAdmin = isAdmin;
    CanCreate = canCreate;
  }

  /// <summary>Derives a new login verifier using a fresh salt.</summary>
  public static ZoneTreeBlobUser Create(string name, string password, bool isAdmin = false, bool canCreate = false)
  {
    ArgumentException.ThrowIfNullOrEmpty(password);
    return new(name, Scram.Derive(password, Scram.NewSalt(), Scram.DefaultIterations), isAdmin, canCreate);
  }

  /// <summary>Loads a previously saved verifier and its grants without needing the original password.</summary>
  public static ZoneTreeBlobUser FromCredential(string name, ReadOnlySpan<byte> salt, int iterations,
      ReadOnlySpan<byte> storedKey, ReadOnlySpan<byte> serverKey, bool isAdmin = false, bool canCreate = false)
  {
    if (storedKey.Length != 32 || serverKey.Length != 32 || iterations < Scram.DefaultIterations || salt.IsEmpty)
      throw new ArgumentException("Invalid SCRAM-SHA-256 verifier.");
    return new(name, new ScramCredential(salt.ToArray(), iterations, storedKey.ToArray(), serverKey.ToArray()), isAdmin, canCreate);
  }
}

internal sealed class BlobUsers(IEnumerable<ZoneTreeBlobUser> users)
{
  readonly Dictionary<string, ZoneTreeBlobUser> logins = users.ToDictionary(u => u.Name, StringComparer.Ordinal);
  internal ValueTask<ZoneTreeBlobUser> FindAsync(string name, CancellationToken token)
      => ValueTask.FromResult(logins.GetValueOrDefault(name ?? string.Empty));
}
