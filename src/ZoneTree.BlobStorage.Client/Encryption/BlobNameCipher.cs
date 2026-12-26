using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// Encrypts the names of the blobs of a container. A name always gives the same encrypted name, as it could not be found
/// otherwise. Each part between slashes is encrypted on its own, for its folder, so the same part looks different elsewhere.
/// </summary>
/// <remarks>
/// A part becomes 16 bytes of a keyed hash of its folder and itself, then its text XORed with bytes derived from that hash,
/// in Base64. So two parts share those bytes only if they are the same, and the hash shows whether a name was changed.
/// </remarks>
internal sealed class BlobNameCipher(BlobEncryptionKey key, string container)
{
  const int HashLength = 16;
  static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
  readonly string container = container;
  readonly byte[] hashKey = key.Derive(Utf8.GetBytes(container), "zonetree name hash"u8);
  readonly byte[] textKey = key.Derive(Utf8.GetBytes(container), "zonetree name text"u8);

  byte[] HashOf(string folder, byte[] part)
      => HMACSHA256.HashData(hashKey, FormatBytes.Of((folder, part), static (writer, place) =>
      {
        writer.WriteString(place.folder);
        writer.WriteBytes(place.part);
      }))[..HashLength];

  void Apply(ReadOnlySpan<byte> hash, Span<byte> text)
  {
    var pad = new byte[text.Length];
    HKDF.Expand(HashAlgorithmName.SHA256, textKey, pad, hash);
    for (var index = 0; index < text.Length; ++index)
      text[index] ^= pad[index];
  }

  /// <summary>Encrypts a name, or a prefix that ends with a slash.</summary>
  /// <remarks>A name that is longer than any blob's gives one that no blob has.</remarks>
  internal string Encrypt(string name)
  {
    if (name.Length > BlobNames.MaximumBlobLength)
      return Base64Url.EncodeToString(HashOf("", Utf8.GetBytes(name)));
    var encrypted = new StringBuilder();
    for (var start = 0; ;)
    {
      var end = name.IndexOf('/', start);
      var part = Utf8.GetBytes(name[start..(end < 0 ? name.Length : end)]);
      // An empty part stays empty, so a listing of a folder finds what is in it.
      if (part.Length != 0)
      {
        var hash = HashOf(name[..start], part);
        Apply(hash, part);
        encrypted.Append(Base64Url.EncodeToString([.. hash, .. part]));
      }
      if (end < 0)
        return encrypted.ToString();
      encrypted.Append('/');
      start = end + 1;
    }
  }

  /// <summary>Decrypts a name, or a prefix that ends with a slash.</summary>
  /// <exception cref="BlobDecryptionException">The name is not one that this key encrypted for this container.</exception>
  internal string Decrypt(string encrypted)
  {
    var name = new StringBuilder();
    foreach (var range in encrypted.AsSpan().Split('/'))
    {
      if (range.Start.Value != 0)
        name.Append('/');
      if (range.Start.Equals(range.End))
        continue;
      try
      {
        var bytes = Base64Url.DecodeFromChars(encrypted.AsSpan(range));
        if (bytes.Length > HashLength)
        {
          var part = bytes[HashLength..];
          Apply(bytes.AsSpan(0, HashLength), part);
          if (CryptographicOperations.FixedTimeEquals(HashOf(name.ToString(), part), bytes.AsSpan(0, HashLength)))
          {
            name.Append(Utf8.GetString(part));
            continue;
          }
        }
      }
      catch (FormatException) { }
      throw new BlobDecryptionException($"The name '{encrypted}' in container '{container}' was not encrypted with this name key.");
    }
    return name.ToString();
  }
}
