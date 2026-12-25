using System.Diagnostics.CodeAnalysis;

namespace ZoneTree.BlobStorage;

/// <summary>
/// Identifies a staged blob by its container and id. Use <see cref="ToString"/> to store a reference
/// and <see cref="Parse"/> to read it back.
/// </summary>
public sealed record BlobReference
{
  const int IdLength = 32;
  const char Separator = '/';

  /// <summary>A reference to the blob with an id in a container.</summary>
  /// <exception cref="ArgumentException">The container's name breaks the rules of container names, or the id is not one a stage gave.</exception>
  public BlobReference(string container, string id)
  {
    BlobNames.ValidateContainer(container);
    if (!IsId(id))
      throw new ArgumentException("A blob's id is 32 lowercase hexadecimal digits, as a stage gives it.", nameof(id));
    Container = container;
    Id = id;
  }

  /// <summary>The name of the blob's container.</summary>
  public string Container { get; }

  /// <summary>The blob's id in its container: 32 lowercase hexadecimal digits.</summary>
  public string Id { get; }

  /// <summary>The blob's id followed by a slash and the container's name.</summary>
  public override string ToString() => Id + Separator + Container;

  /// <summary>Reads a reference from the text <see cref="ToString"/> gave.</summary>
  /// <exception cref="FormatException">The text is not a reference.</exception>
  public static BlobReference Parse(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    return TryParse(text, out var reference) ? reference : throw new FormatException($"'{text}' is not a blob reference.");
  }

  /// <summary>Reads a reference from the text <see cref="ToString"/> gave; false if it is not one.</summary>
  public static bool TryParse(string text, [NotNullWhen(true)] out BlobReference reference)
  {
    reference = null;
    if (text == null || text.Length <= IdLength + 1 || text[IdLength] != Separator)
      return false;
    var id = text[..IdLength];
    var container = text[(IdLength + 1)..];
    if (!IsId(id) || !BlobNames.IsContainer(container))
      return false;
    reference = new BlobReference(container, id);
    return true;
  }

  static bool IsId(string id)
  {
    if (id is not { Length: IdLength })
      return false;
    foreach (var character in id)
    {
      if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
        return false;
    }
    return true;
  }
}

/// <summary>A durable blob that can be read by reference until it expires.</summary>
public sealed record BlobStage(BlobReference Reference, BlobProperties Properties, DateTimeOffset ExpiresAt);
