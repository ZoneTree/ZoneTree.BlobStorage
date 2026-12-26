using System.Security.Cryptography;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// A secret key that encrypts blobs, and its name. The name is stored with each blob, readable, and says which key opens
/// it. The server never gets the key. Without the key the blobs cannot be read, so keep a copy of it in a safe place.
/// </summary>
public sealed class BlobEncryptionKey
{
  /// <summary>The length of a key, in bytes.</summary>
  public const int Size = 32;

  const int MaximumNameLength = 64;
  readonly byte[] secret;

  /// <summary>Uses random bytes that you keep, 32 of them, as a key.</summary>
  /// <param name="name">The key's name: up to 64 letters A-Z, digits, dots, underscores or hyphens. Give each key another one.</param>
  /// <param name="secret">The bytes. A password or other text is too easy to guess.</param>
  /// <exception cref="ArgumentException">The name breaks the rules, or the bytes are not 32.</exception>
  public BlobEncryptionKey(string name, ReadOnlySpan<byte> secret)
  {
    if (string.IsNullOrEmpty(name) || name.Length > MaximumNameLength || !name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
      throw new ArgumentException($"A key needs a name of up to {MaximumNameLength} letters A-Z, digits, dots, underscores or hyphens.", nameof(name));
    if (secret.Length != Size)
      throw new ArgumentException($"A key has {Size} bytes.", nameof(secret));
    Name = name;
    this.secret = secret.ToArray();
  }

  /// <summary>The key's name.</summary>
  public string Name { get; }

  /// <summary>Creates a new random key.</summary>
  /// <exception cref="ArgumentException">The name breaks the rules of key names.</exception>
  public static BlobEncryptionKey Create(string name) => new(name, RandomNumberGenerator.GetBytes(Size));

  /// <summary>The key as text, its name and its secret bytes, for a secret store or a file only you can read.</summary>
  public string Export() => $"{Name}:{Convert.ToBase64String(secret)}";

  /// <summary>Reads a key from the text that <see cref="Export"/> gave.</summary>
  /// <exception cref="FormatException">The text is not a key. The message does not repeat it.</exception>
  public static BlobEncryptionKey Parse(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    text = text.Trim();
    var separator = text.IndexOf(':');
    var bytes = new byte[Size + 1];
    if (separator > 0 && Convert.TryFromBase64String(text[(separator + 1)..], bytes, out var length))
    {
      try { return new BlobEncryptionKey(text[..separator], bytes.AsSpan(0, length)); }
      catch (ArgumentException) { }
    }
    throw new FormatException("The text is not an encryption key. It has a name, a colon and 32 bytes in Base64.");
  }

  /// <summary>The key's name, so that a log never has the secret.</summary>
  public override string ToString() => Name;

  internal bool Matches(BlobEncryptionKey other) => CryptographicOperations.FixedTimeEquals(secret, other.secret);

  /// <summary>Makes a key for one purpose, so that no two uses share one.</summary>
  internal byte[] Derive(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> purpose)
  {
    var key = new byte[Size];
    HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, salt, purpose);
    return key;
  }
}
