namespace ZoneTree.BlobStorage.Client;

/// <summary>How a container encrypts what it stores.</summary>
public sealed class BlobEncryptionOptions
{
  /// <summary>The key that encrypts every blob written from now on.</summary>
  public required BlobEncryptionKey Key { get; init; }

  /// <summary>Earlier keys, which still open the blobs that they encrypted.</summary>
  public IReadOnlyList<BlobEncryptionKey> OlderKeys { get; init; } = [];

  /// <summary>
  /// The key that encrypts the names of blobs; null to leave them readable. It may be the same as <see cref="Key"/>.
  /// Keep it when you change <see cref="Key"/>, as another one does not find the names there are. So choose it while the
  /// container is empty.
  /// </summary>
  /// <remarks>
  /// Each part of a name between slashes is encrypted on its own, so folders stay. A listing then takes whole folders
  /// as its prefix, such as <c>photos/2026/</c>, only a slash as its delimiter, and is not in the order of the names.
  /// </remarks>
  public BlobEncryptionKey NameKey { get; init; }

  /// <summary>The keys that open blobs, by their names.</summary>
  internal Dictionary<string, BlobEncryptionKey> ReadKeys()
  {
    ArgumentNullException.ThrowIfNull(Key);
    ArgumentNullException.ThrowIfNull(OlderKeys);
    var keys = new Dictionary<string, BlobEncryptionKey>(StringComparer.Ordinal);
    foreach (var key in OlderKeys.Prepend(Key))
    {
      ArgumentNullException.ThrowIfNull(key, nameof(OlderKeys));
      if (!keys.TryAdd(key.Name, key) && !keys[key.Name].Matches(key))
        throw new ArgumentException($"Two different keys have the name '{key.Name}'.");
    }
    return keys;
  }
}

/// <summary>Encrypts containers.</summary>
public static class BlobEncryptionExtensions
{
  /// <summary>
  /// Encrypts everything written to a container, in this process, before it goes to the server, and decrypts what is read.
  /// The names of the blobs stay readable. Blobs that are there already and are not encrypted can still be read.
  /// </summary>
  /// <param name="container">A container that a <see cref="ZoneTreeBlobClient"/> opened.</param>
  /// <param name="key">The key.</param>
  /// <exception cref="ArgumentException">The container is encrypted already, or another storage opened it.</exception>
  public static EncryptedBlobContainer WithEncryption(this IBlobContainer container, BlobEncryptionKey key)
      => container.WithEncryption(new BlobEncryptionOptions { Key = key });

  /// <summary>Encrypts a container, as <see cref="WithEncryption(IBlobContainer, BlobEncryptionKey)"/> does, with several keys or encrypted names.</summary>
  /// <param name="container">A container that a <see cref="ZoneTreeBlobClient"/> opened.</param>
  /// <param name="options">The keys.</param>
  /// <exception cref="ArgumentException">The container is encrypted already, another storage opened it, or two different keys have one name.</exception>
  public static EncryptedBlobContainer WithEncryption(this IBlobContainer container, BlobEncryptionOptions options)
  {
    ArgumentNullException.ThrowIfNull(container);
    ArgumentNullException.ThrowIfNull(options);
    if (container is EncryptedBlobContainer)
      throw new ArgumentException("The container is encrypted already.", nameof(container));
    return new EncryptedBlobContainer(container as RemoteBlobContainer ??
        throw new ArgumentException($"Only a container that a {nameof(ZoneTreeBlobClient)} opened can be encrypted.", nameof(container)), options);
  }
}
