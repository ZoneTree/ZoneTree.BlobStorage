namespace ZoneTree.BlobStorage;

/// <summary>Operations a principal may perform on a container.</summary>
[Flags]
public enum BlobPermissions
{
  /// <summary>Nothing.</summary>
  None = 0,

  /// <summary>Read the object.</summary>
  Read = 1,

  /// <summary>Write the object. Writing reads nothing: a principal that only writes cannot read.</summary>
  Write = 2,

  /// <summary>Administer the object.</summary>
  Administer = 4,

  /// <summary>Every permission.</summary>
  All = Read | Write | Administer
}

/// <summary>Permissions granted to everyone and additional grants for individual principals.</summary>
public sealed record ObjectPermissions
{
  /// <summary>The permissions every principal holds, including anonymous clients when enabled.</summary>
  public BlobPermissions Everyone { get; init; }

  /// <summary>The permissions of principals by their identity, which add to everyone's.</summary>
  public IReadOnlyDictionary<string, BlobPermissions> Principals { get; init; }
      = new Dictionary<string, BlobPermissions>(StringComparer.Ordinal);

  /// <summary>The permissions of an object only its creator may use.</summary>
  /// <exception cref="ArgumentException">The creator has no identity.</exception>
  public static ObjectPermissions Private(string creator)
  {
    if (string.IsNullOrWhiteSpace(creator))
      throw new ArgumentException("The creator of an object has an identity.", nameof(creator));
    return new ObjectPermissions
    {
      Principals = new Dictionary<string, BlobPermissions>(StringComparer.Ordinal) { [creator] = BlobPermissions.All }
    };
  }

  /// <summary>The permissions a principal holds: everyone's, and its own.</summary>
  public BlobPermissions Of(string principal)
      => Everyone | (principal != null && Principals != null && Principals.TryGetValue(principal, out var own) ? own : BlobPermissions.None);

  /// <summary>Checks the permissions.</summary>
  /// <exception cref="ArgumentException">A principal has no identity, or a permission is not defined.</exception>
  public void Validate()
  {
    Check(Everyone, "everyone");
    if (Principals == null)
      throw new ArgumentException("The permissions name no principals; an empty set names none.", nameof(Principals));
    foreach (var (principal, permissions) in Principals)
    {
      if (string.IsNullOrWhiteSpace(principal) || principal.Any(char.IsControl))
        throw new ArgumentException("A principal of an object's permissions has an identity, with no control characters.", nameof(Principals));
      Check(permissions, $"principal '{principal}'");
    }
  }

  static void Check(BlobPermissions permissions, string holder)
  {
    if ((permissions & ~BlobPermissions.All) != 0)
      throw new ArgumentException($"The permissions of {holder} are not defined.", nameof(permissions));
  }
}
