using System.Buffers.Text;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// What opens an encrypted blob: the random key of its contents, with its content type and metadata. It is stored as the
/// blob's only metadata entry, encrypted with the user's key. So another key takes a new seal, not new contents.
/// </summary>
/// <remarks>
/// The entry has the format, the name of the user's key, a colon, and in Base64 a random salt followed by the encrypted
/// fields and their tag. The salt gives each seal a key of its own. The seal is bound to its container and blob name, so the
/// server cannot pass off one blob as another.
/// </remarks>
internal sealed record BlobSeal(byte[] ContentKey, string ContentType, IReadOnlyDictionary<string, string> Metadata)
{
  internal const string Entry = "zonetree-encryption";
  const string Format = "1:";
  const int SaltLength = 32;
  static readonly int TagLength = AesGcm.TagByteSizes.MaxSize;
  // Each seal has a key of its own, for this one message.
  static readonly byte[] Nonce = new byte[AesGcm.NonceByteSizes.MaxSize];

  /// <summary>Whether the user uploaded the blob in parts, each encrypted on its own.</summary>
  internal bool InParts { get; init; }

  /// <summary>For a blob in parts, once complete, the digest of the numbers and sizes of its parts; null otherwise.</summary>
  internal byte[] PartsDigest { get; init; }

  /// <summary>For a complete blob in parts, its size before encryption.</summary>
  internal long PartsSize { get; init; }

  internal static BlobSeal Create(string contentType, IReadOnlyDictionary<string, string> metadata, bool inParts = false)
      => new(RandomNumberGenerator.GetBytes(BlobEncryptionKey.Size), contentType, Copy(metadata)) { InParts = inParts };

  // The caller may change its dictionary later.
  internal static IReadOnlyDictionary<string, string> Copy(IReadOnlyDictionary<string, string> metadata)
      => metadata is { Count: > 0 } ? new Dictionary<string, string>(metadata) : ReadOnlyDictionary<string, string>.Empty;

  static byte[] Place(string keyName, string container, string name) => FormatBytes.Of((keyName, container, name), static (writer, place) =>
  {
    writer.WriteString(Format);
    writer.WriteString(place.keyName);
    writer.WriteString(place.container);
    writer.WriteString(place.name);
  });

  /// <summary>Encrypts the seal for a blob, or for a staged one, which has no name.</summary>
  /// <exception cref="ArgumentException">The content type and metadata are too long.</exception>
  internal IReadOnlyDictionary<string, string> Close(BlobEncryptionKey key, string container, string name)
  {
    var plain = FormatBytes.Of(this, static (writer, seal) =>
    {
      writer.WriteBytes(seal.ContentKey);
      writer.WriteString(seal.ContentType);
      writer.WriteStringMap(seal.Metadata);
      writer.WriteBool(seal.InParts);
      writer.WriteOptionalBytes(seal.PartsDigest);
      writer.WriteLong(seal.PartsSize);
    });
    var sealedBytes = new byte[SaltLength + plain.Length + TagLength];
    var salt = sealedBytes.AsSpan(0, SaltLength);
    RandomNumberGenerator.Fill(salt);
    using (var cipher = new AesGcm(key.Derive(salt, "zonetree blob seal"u8), TagLength))
      cipher.Encrypt(Nonce, plain, sealedBytes.AsSpan(SaltLength, plain.Length), sealedBytes.AsSpan(^TagLength..), Place(key.Name, container, name));
    CryptographicOperations.ZeroMemory(plain);
    var text = $"{Format}{key.Name}:{Base64Url.EncodeToString(sealedBytes)}";
    if (Entry.Length + text.Length > BlobNames.MaximumMetadataLength)
      throw new ArgumentException($"The content type and metadata of a blob are too long to encrypt. They take {plain.Length} bytes, and " +
          $"{Base64Url.GetMaxDecodedLength(BlobNames.MaximumMetadataLength - Entry.Length - Format.Length - key.Name.Length - 1) - SaltLength - TagLength} fit.");
    return new Dictionary<string, string>(1) { [Entry] = text };
  }

  /// <summary>The name of the key that closed the seal of a blob; null if the blob has none.</summary>
  internal static string KeyNameOf(IReadOnlyDictionary<string, string> metadata)
      => metadata != null && metadata.TryGetValue(Entry, out var text) && text.StartsWith(Format, StringComparison.Ordinal) &&
          text.IndexOf(':', Format.Length) is > 0 and var end ? text[Format.Length..end] : null;

  /// <summary>Opens the seal of a blob, or of a staged one, which has no name; null if the blob is not encrypted.</summary>
  /// <exception cref="BlobDecryptionException">The blob needs another key, or its seal was changed or belongs to another blob.</exception>
  internal static BlobSeal Open(IReadOnlyDictionary<string, string> metadata, Dictionary<string, BlobEncryptionKey> keys, string container, string name)
  {
    if (metadata == null || !metadata.ContainsKey(Entry))
      return null;
    var what = name == null ? $"The staged blob of container '{container}'" : $"Blob '{name}' of container '{container}'";
    var keyName = KeyNameOf(metadata) ?? throw new BlobDecryptionException($"{what} has a damaged encryption entry.");
    if (!keys.TryGetValue(keyName, out var key))
      throw new BlobDecryptionException($"{what} needs the key '{keyName}'. Add it to the older keys.");
    try
    {
      var sealedBytes = Base64Url.DecodeFromChars(metadata[Entry].AsSpan(Format.Length + keyName.Length + 1));
      if (sealedBytes.Length > SaltLength + TagLength)
      {
        var plain = new byte[sealedBytes.Length - SaltLength - TagLength];
        using (var cipher = new AesGcm(key.Derive(sealedBytes.AsSpan(0, SaltLength), "zonetree blob seal"u8), TagLength))
          cipher.Decrypt(Nonce, sealedBytes.AsSpan(SaltLength, plain.Length), sealedBytes.AsSpan(^TagLength..), plain, Place(keyName, container, name));
        return FormatBytes.Read(plain, static (ref FormatReader reader) =>
            new BlobSeal(reader.ReadBytes().ToArray(), reader.ReadString(), reader.ReadStringMap())
            {
              InParts = reader.ReadBool(), PartsDigest = reader.ReadOptionalBytes(), PartsSize = reader.ReadLong()
            });
      }
    }
    catch (Exception error) when (error is FormatException or AuthenticationTagMismatchException or InvalidDataException) { }
    throw new BlobDecryptionException($"{what} cannot be opened. Its key '{keyName}' is another one than here, or it was changed or moved on the server.");
  }
}
