namespace ZoneTree.BlobStorage.Server;

/// <summary>A login backed by a SCRAM-SHA-256 verifier.</summary>
public sealed class ZoneTreeBlobUser
{
  internal ScramCredential Credential { get; }
  public string Name { get; }
  public bool IsAdmin { get; }
  public bool CanCreate { get; }
  public ReadOnlyMemory<byte> Salt => Credential.Salt;
  public int Iterations => Credential.Iterations;
  public ReadOnlyMemory<byte> StoredKey => Credential.StoredKey;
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

  public static ZoneTreeBlobUser Create(string name, string password, bool isAdmin = false, bool canCreate = false)
  {
    ArgumentException.ThrowIfNullOrEmpty(password);
    return new(name, Scram.Derive(password, Scram.NewSalt(), Scram.DefaultIterations), isAdmin, canCreate);
  }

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
