using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// A container whose blobs are encrypted in this process, so the server and its backups have only encrypted contents,
/// content types and metadata, and with a <see cref="BlobEncryptionOptions.NameKey"/> encrypted names too.
/// <see cref="BlobEncryptionExtensions.WithEncryption(IBlobContainer, BlobEncryptionKey)"/> makes it.
/// </summary>
/// <remarks>
/// It works as other containers do, apart from this:
/// <list type="bullet">
/// <item>It also reads blobs that are not encrypted, as they are. What it uploads is always encrypted.</item>
/// <item>Encrypted contents that were changed, reordered or cut off fail with <see cref="BlobCorruptionException"/>. The server
/// can still delete a blob, give an earlier version of it, or put one that is not encrypted in its place.</item>
/// <item>Listings have the encrypted sizes, a little larger, and no content types. The properties of a blob have the real ones.</item>
/// <item>Checksums and quotas are of the encrypted bytes.</item>
/// <item>A copy or a rename needs <see cref="BlobPermissions.Read"/> too, as it seals the blob's key for its new name.</item>
/// <item>It takes no appends.</item>
/// </list>
/// </remarks>
public sealed class EncryptedBlobContainer : IBlobContainer
{
  const int MostLayouts = 64;
  const int ChangesAtOnce = 16;
  readonly RemoteBlobContainer container;
  readonly BlobEncryptionOptions options;
  readonly Dictionary<string, BlobEncryptionKey> keys;
  readonly BlobNameCipher names;
  // The layouts of blobs in parts read lately, and null for those that are not encrypted, so that the next range of one needs
  // no request to find its place.
  readonly ConcurrentDictionary<(string Name, string VersionTag), EncryptedLayout> layouts = new();

  internal EncryptedBlobContainer(RemoteBlobContainer container, BlobEncryptionOptions options)
  {
    this.container = container;
    this.options = options;
    keys = options.ReadKeys();
    if (options.NameKey != null)
      names = new BlobNameCipher(options.NameKey, container.Name);
  }

  /// <inheritdoc/>
  public string Name => container.Name;

  // Names.

  /// <summary>The name the server has for a blob, which may be one that no blob can have.</summary>
  string Stored(string name)
  {
    ArgumentNullException.ThrowIfNull(name);
    return names == null ? name : names.Encrypt(name);
  }

  /// <summary>The name the server gets for a blob that is written.</summary>
  /// <exception cref="ArgumentException">The name breaks the rules of blob names, or is too long once encrypted.</exception>
  string StoredForWrite(string name)
  {
    BlobNames.ValidateBlob(name);
    var stored = Stored(name);
    return stored.Length <= BlobNames.MaximumBlobLength ? stored
        : throw new ArgumentException($"The encrypted name of the blob would have {stored.Length} characters, and at most {BlobNames.MaximumBlobLength} are possible.", nameof(name));
  }

  string StoredPrefix(string prefix)
      => names == null || string.IsNullOrEmpty(prefix) ? prefix : prefix.EndsWith('/') ? names.Encrypt(prefix)
          : throw new ArgumentException("With encrypted names, a prefix is a whole folder and ends with a slash.", nameof(prefix));

  string Reveal(string stored) => names == null || stored == null ? stored : names.Decrypt(stored);

  // Seals.

  internal IReadOnlyDictionary<string, string> Close(BlobSeal seal, string name) => seal.Close(options.Key, Name, name);

  BlobSeal Open(IReadOnlyDictionary<string, string> metadata, string name) => BlobSeal.Open(metadata, keys, Name, name);

  (BlobSeal Seal, BlobUploadOptions Options) Seal(string name, BlobUploadOptions upload, bool inParts = false)
  {
    BlobNames.ValidateUpload(upload);
    var seal = BlobSeal.Create(upload?.ContentType, upload?.Metadata, inParts);
    return (seal, new BlobUploadOptions { Metadata = Close(seal, name), Conditions = upload?.Conditions });
  }

  /// <summary>The properties of a blob as it was before its encryption. One without a seal is not encrypted.</summary>
  internal BlobProperties Reveal(BlobProperties stored, string name, BlobSeal seal)
      => seal == null ? stored with { Name = name } : stored with
      {
        Name = name,
        Size = !seal.InParts ? EncryptedLayout.PlainSize(stored.Size) : seal.PartsDigest != null ? seal.PartsSize : throw Incomplete(name),
        ContentType = seal.ContentType,
        Metadata = seal.Metadata
      };

  BlobProperties Reveal(BlobProperties stored, string name) => Reveal(stored, name, Open(stored.Metadata, name));

  BlobCorruptionException Incomplete(string name) => new($"Blob '{name}' of container '{Name}' was made from an encrypted upload that did not complete here.");

  // Writes.

  async Task<BlobProperties> WriteAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions upload, CancellationToken cancellationToken)
  {
    var stored = StoredForWrite(name);
    var (seal, sealedOptions) = Seal(name, upload);
    var size = EncryptedLayout.StoredSize(content.Length);
    if (size > WireBlobs.MaximumPieceBytes)
    {
      using var stream = new EncryptingStream(content, seal.ContentKey, 0);
      return Reveal(await container.UploadAsync(stored, stream, sealedOptions, cancellationToken).ConfigureAwait(false), name, seal);
    }
    using var buffer = new RentedBuffer((int)size);
    var length = PieceEncryptor.EncryptAll(seal.ContentKey, 0, content.Span, buffer.Array);
    return Reveal(await container.UploadAsync(stored, buffer.Array.AsMemory(0, length), sealedOptions, cancellationToken).ConfigureAwait(false), name, seal);
  }

  /// <inheritdoc/>
  public Task<BlobProperties> UploadAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions options = null,
      CancellationToken cancellationToken = default)
      => WriteAsync(name, content, options, cancellationToken);

  /// <inheritdoc/>
  public async Task<BlobProperties> UploadAsync(string name, Stream content, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(content);
    var stored = StoredForWrite(name);
    var (seal, sealedOptions) = Seal(name, options);
    using var stream = new EncryptingStream(content, seal.ContentKey, 0);
    return Reveal(await container.UploadAsync(stored, stream, sealedOptions, cancellationToken).ConfigureAwait(false), name, seal);
  }

  /// <inheritdoc/>
  public async Task<IReadOnlyList<BlobProperties>> UploadManyAsync(IEnumerable<BlobUploadContent> blobs, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(blobs);
    // The batch copies each small blob before it takes the next one, so one buffer is enough.
    using var buffer = new RentedBuffer(WireBlobs.MaximumBatchedBytes);
    return await container.UploadManyAsync(blobs, new((int)EncryptedLayout.PlainSize(WireBlobs.MaximumBatchedBytes),
        blob =>
        {
          var stored = StoredForWrite(blob.Name);
          var (seal, sealedOptions) = Seal(blob.Name, blob.Options);
          var length = PieceEncryptor.EncryptAll(seal.ContentKey, 0, blob.Content.Span, buffer.Array);
          return (new(stored, buffer.Array.AsMemory(0, length), sealedOptions), properties => Reveal(properties, blob.Name, seal));
        },
        (blob, token) => WriteAsync(blob.Name, blob.Content, blob.Options, token)), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Encrypted containers take no appends.</summary>
  /// <exception cref="NotSupportedException">Always.</exception>
  public Task<BlobProperties> AppendAsync(string name, ReadOnlyMemory<byte> content, BlobAppendOptions options = null, CancellationToken cancellationToken = default)
      => throw NoAppends();

  /// <summary>Encrypted containers take no appends.</summary>
  /// <exception cref="NotSupportedException">Always.</exception>
  public Task<BlobProperties> AppendAsync(string name, Stream content, BlobAppendOptions options = null, CancellationToken cancellationToken = default)
      => throw NoAppends();

  static NotSupportedException NoAppends() => new("An encrypted container takes no appends. Upload a blob in parts, or one for each record.");

  /// <inheritdoc/>
  public async Task<IBlobUpload> BeginUploadAsync(string name, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    var stored = StoredForWrite(name);
    var (seal, sealedOptions) = Seal(name, options, inParts: true);
    return new EncryptedBlobUpload(this, (RemoteBlobUpload)await container.BeginUploadAsync(stored, sealedOptions, cancellationToken).ConfigureAwait(false), name, seal);
  }

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">The upload was not begun by an encrypted container, or needs a key that was not given.</exception>
  public async Task<IBlobUpload> ResumeUploadAsync(string id, CancellationToken cancellationToken = default)
  {
    var upload = (RemoteBlobUpload)await container.ResumeUploadAsync(id, cancellationToken).ConfigureAwait(false);
    var name = Reveal(upload.Name);
    var seal = Open(upload.Metadata, name);
    return name != null && seal is { InParts: true } ? new EncryptedBlobUpload(this, upload, name, seal)
        : throw new BlobDecryptionException($"Upload '{id}' was not begun as an encrypted upload in parts.");
  }

  /// <inheritdoc/>
  public async IAsyncEnumerable<BlobUploadItem> EnumerateUploadsAsync(string prefix = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    await foreach (var item in container.EnumerateUploadsAsync(StoredPrefix(prefix), cancellationToken).ConfigureAwait(false))
      yield return item with { Name = Reveal(item.Name) };
  }

  // Copies and renames, which seal the blob's key for its new place. Its contents stay as they are, encrypted or not.

  /// <summary>
  /// The conditions of a request that replaces the seal of the version just read: the caller's, and that it is still this one.
  /// </summary>
  static BlobConditions Pin(BlobConditions conditions, string versionTag)
      => conditions?.IfMatch is { } tag && tag != BlobConditions.AnyVersion && tag != versionTag
          ? throw new BlobConditionFailedException($"The blob has version {versionTag}, not {tag}.")
          : new BlobConditions(versionTag, conditions?.IfNoneMatch);

  /// <summary>Reads a blob's properties and writes a new seal from them, again if the blob changed in between.</summary>
  static async Task<BlobProperties> ResealAsync(Func<Task<BlobProperties>> read, Func<BlobProperties, Task<BlobProperties>> write)
  {
    string tried = null;
    ExceptionDispatchInfo failure = null;
    while (true)
    {
      var found = await read().ConfigureAwait(false);
      // The same version again, so a condition of the caller's own failed.
      if (found.VersionTag == tried)
        failure.Throw();
      tried = found.VersionTag;
      try { return await write(found).ConfigureAwait(false); }
      catch (BlobConditionFailedException error) { failure = ExceptionDispatchInfo.Capture(error); }
    }
  }

  /// <inheritdoc/>
  /// <remarks>Another source container must be encrypted with the same keys.</remarks>
  public async Task<BlobProperties> CopyAsync(string sourceName, string destinationName, BlobCopyOptions options = null, CancellationToken cancellationToken = default)
  {
    BlobNames.ValidateBlob(sourceName);
    var destination = StoredForWrite(destinationName);
    if (options != null)
      BlobNames.ValidateUpload(new BlobUploadOptions { ContentType = options.ContentType, Metadata = options.Metadata });
    var source = options?.SourceContainer is not { } other || other == Name ? this
        : new EncryptedBlobContainer(await container.Storage.ContainerAsync(other, cancellationToken).ConfigureAwait(false), this.options);
    var stored = source.Stored(sourceName);
    return await ResealAsync(
        () => options?.SourceVersionTag is { } tag ? source.container.GetPropertiesAsync(stored, tag, cancellationToken)
            : source.container.GetPropertiesAsync(stored, cancellationToken),
        async found =>
        {
          var seal = source.Open(found.Metadata, sourceName);
          seal = seal == null ? null : seal with
          {
            ContentType = options?.ContentType ?? seal.ContentType,
            Metadata = options?.Metadata is { } metadata ? BlobSeal.Copy(metadata) : seal.Metadata
          };
          var copy = await container.CopyAsync(stored, destination, new BlobCopyOptions
          {
            SourceContainer = options?.SourceContainer,
            SourceVersionTag = options?.SourceVersionTag,
            SourceConditions = Pin(options?.SourceConditions, found.VersionTag),
            Conditions = options?.Conditions,
            ContentType = seal == null ? options?.ContentType : null,
            Metadata = seal == null ? options?.Metadata : Close(seal, destinationName)
          }, cancellationToken).ConfigureAwait(false);
          return Reveal(copy, destinationName, seal);
        }).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public Task<BlobProperties> RenameAsync(string name, string newName, BlobConditions conditions = null, BlobConditions destinationConditions = null,
      CancellationToken cancellationToken = default)
  {
    BlobNames.ValidateBlob(name);
    var (from, to) = (Stored(name), StoredForWrite(newName));
    return ResealAsync(() => container.GetPropertiesAsync(from, cancellationToken), async found =>
    {
      var seal = Open(found.Metadata, name);
      return Reveal(await container.RenameAsync(from, to, Pin(conditions, found.VersionTag), destinationConditions,
          seal == null ? null : Close(seal, newName), cancellationToken).ConfigureAwait(false), newName, seal);
    });
  }

  /// <summary>
  /// Changes to the current <see cref="BlobEncryptionOptions.Key"/> every blob and earlier version that one of the
  /// <see cref="BlobEncryptionOptions.OlderKeys"/> encrypted. Their contents stay where they are, so none are uploaded or
  /// downloaded. Returns how many it changed.
  /// </summary>
  /// <remarks>
  /// First give the new key to every application that writes here. Afterwards the older keys are needed only for backups made
  /// before, for uploads in parts begun before, and for staged blobs that have not expired. Blobs that are not encrypted stay
  /// so. A blob that fails does not stop the others, and the first error comes at the end. It is safe to repeat.
  /// </remarks>
  /// <exception cref="BlobDecryptionException">A blob needs a key that was not given, or is not the one that was encrypted under its name. The others were changed.</exception>
  public async Task<long> ChangeKeyAsync(CancellationToken cancellationToken = default)
  {
    var changed = 0L;
    Exception first = null;
    await Parallel.ForEachAsync(container.EnumerateVersionsAsync(cancellationToken: cancellationToken),
        new ParallelOptions { MaxDegreeOfParallelism = ChangesAtOnce, CancellationToken = cancellationToken }, async (item, token) =>
        {
          if (item.IsDeleteMarker)
            return;
          try
          {
            var found = await container.GetPropertiesAsync(item.Name, item.VersionTag, token).ConfigureAwait(false);
            if (!found.Metadata.ContainsKey(BlobSeal.Entry) || BlobSeal.KeyNameOf(found.Metadata) == options.Key.Name)
              return;
            var name = Reveal(item.Name);
            if (Open(found.Metadata, name) is { } seal &&
                await container.SetMetadataAsync(item.Name, item.VersionTag, Close(seal, name), token).ConfigureAwait(false))
              Interlocked.Increment(ref changed);
          }
          catch (BlobNotFoundException) { } // It was deleted or replaced since.
          catch (Exception error) when (error is BlobDecryptionException or BlobCorruptionException)
          {
            Interlocked.CompareExchange(ref first, error, null);
          }
        }).ConfigureAwait(false);
    if (first != null)
      ExceptionDispatchInfo.Throw(first);
    return changed;
  }

  // Reads.

  /// <summary>Opens the seal of a download and finds where its pieces are. Both are null for a blob that is not encrypted.</summary>
  (BlobSeal Seal, EncryptedLayout Layout) Read(BlobDownload download, string name)
  {
    var seal = Open(download.Properties.Metadata, name);
    if (seal == null)
      return default;
    if (!seal.InParts)
      return (seal, EncryptedLayout.OfWhole(download.Properties.Size));
    if (seal.PartsDigest == null)
      throw Incomplete(name);
    var parts = (download.Content as BlobContentStream)?.Parts ?? [];
    var layout = EncryptedLayout.OfParts(parts.Select(static part => (part.Number, part.Size)));
    return parts.Count != 0 && layout.Digest().AsSpan().SequenceEqual(seal.PartsDigest) ? (seal, layout)
        : throw new BlobCorruptionException($"Parts of blob '{name}' of container '{Name}' are missing or were changed.");
  }

  BlobDownload Plain(BlobDownload download, string name)
      => new(Reveal(download.Properties, name, seal: null), download.Offset, download.Length, download.Content);

  BlobDownload Decrypt(BlobDownload download, string name, BlobSeal seal, EncryptedLayout layout, long offset, EncryptedRange range)
      => new(Reveal(download.Properties, name, seal), offset, range.PlainLength,
          new DecryptingStream(name == null ? $"a staged blob of container '{Name}'" : $"blob '{name}'", download.Content, seal.ContentKey, layout, range));

  /// <summary>
  /// Opens a download of a range. The first request asks for where the range is in most blobs. Its reply says where it is in
  /// this one, and if that differs, as in a blob made of parts or one that is not encrypted, a second one asks for the right
  /// place.
  /// </summary>
  async Task<BlobDownload> DownloadAsync(string name, BlobDownloadOptions options, Func<BlobDownloadOptions, Task<BlobDownload>> download)
  {
    var (offset, length) = (options?.Offset ?? 0, options?.Length);
    ArgumentOutOfRangeException.ThrowIfNegative(offset, nameof(options));
    if (length < 0)
      throw new ArgumentOutOfRangeException(nameof(options), length, "A download reads a length of zero or more.");
    var key = (name, options?.VersionTag);
    EncryptedLayout layout = null;
    var plain = name != null && layouts.TryGetValue(key, out layout) && layout == null;
    // Each turn after the second one means that the blob was replaced in between.
    for (var attempt = 0; attempt < 20; ++attempt)
    {
      // A blob that is smaller now has no place where the last one had it.
      if (layout?.Size < offset)
        layout = null;
      var (start, count) = plain ? (offset, length)
          : layout?.Map(offset, length) is { } expected ? (expected.Offset, expected.Length) : EncryptedLayout.Guess(offset, length);
      BlobDownload opened;
      try
      {
        opened = await download(new BlobDownloadOptions { Offset = start, Length = count, VersionTag = options?.VersionTag, Conditions = options?.Conditions })
            .ConfigureAwait(false);
      }
      catch (ArgumentOutOfRangeException) when (layout != null)
      {
        layout = null;
        continue;
      }
      catch (ArgumentOutOfRangeException) when (!plain && start > offset)
      {
        // It is past the end of a blob that is not encrypted, whose bytes are a little earlier.
        plain = true;
        continue;
      }
      catch (ArgumentOutOfRangeException)
      {
        throw new ArgumentOutOfRangeException(nameof(options), offset, "The range starts past the end of the blob.");
      }
      try
      {
        (var seal, layout) = Read(opened, name);
        plain = seal == null;
        if (name != null && (plain || seal.InParts))
        {
          if (layouts.Count >= MostLayouts)
            layouts.Clear();
          layouts[key] = layout;
        }
        if (plain)
        {
          if (opened.Offset != offset || opened.Length != Math.Min(length ?? long.MaxValue, opened.Properties.Size - offset))
            continue;
          var result = Plain(opened, name);
          opened = null;
          return result;
        }
        var range = layout.Map(offset, length);
        if (range.Length == 0 || opened.Offset == range.Offset && opened.Length >= range.Length)
        {
          var result = Decrypt(opened, name, seal, layout, offset, range);
          opened = null;
          return result;
        }
      }
      finally { opened?.Dispose(); }
    }
    throw new IOException($"Blob '{name}' of container '{Name}' was replaced again and again while a download opened.");
  }

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">The blob needs a key that was not given, or is not the one that was encrypted under this name.</exception>
  public Task<BlobDownload> DownloadAsync(string name, BlobDownloadOptions options = null, CancellationToken cancellationToken = default)
  {
    var stored = Stored(name);
    return DownloadAsync(name, options, request => container.DownloadAsync(stored, request, cancellationToken));
  }

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">A blob needs a key that was not given, or is not the one that was encrypted under its name. It ends the enumeration.</exception>
  public async IAsyncEnumerable<BlobDownloadItem> DownloadManyAsync(IEnumerable<string> names, [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(names);
    // The names that were asked for and have not come back, in order.
    var asked = new Queue<string>();
    var stored = names.Select(name =>
    {
      var encrypted = Stored(name);
      asked.Enqueue(name);
      return encrypted;
    });
    await foreach (var (_, download) in container.DownloadManyAsync(stored, cancellationToken).ConfigureAwait(false))
    {
      var name = asked.Dequeue();
      if (download == null)
      {
        yield return new BlobDownloadItem(name, null);
        continue;
      }
      BlobDownload result;
      try
      {
        var (seal, layout) = Read(download, name);
        result = seal == null ? Plain(download, name) : Decrypt(download, name, seal, layout, 0, layout.MapAll());
      }
      catch
      {
        await download.DisposeAsync().ConfigureAwait(false);
        throw;
      }
      yield return new BlobDownloadItem(name, result);
    }
  }

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">The blob needs a key that was not given, or is not the one that was encrypted under this name.</exception>
  public async Task<BlobProperties> GetPropertiesAsync(string name, CancellationToken cancellationToken = default)
      => Reveal(await container.GetPropertiesAsync(Stored(name), cancellationToken).ConfigureAwait(false), name);

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">The version needs a key that was not given, or is not one that was encrypted under this name.</exception>
  public async Task<BlobProperties> GetPropertiesAsync(string name, string versionTag, CancellationToken cancellationToken = default)
      => Reveal(await container.GetPropertiesAsync(Stored(name), versionTag, cancellationToken).ConfigureAwait(false), name);

  /// <inheritdoc/>
  /// <remarks>The sizes are those of the encrypted bytes, and the content types are missing. With encrypted names, the prefix is a
  /// folder that ends with a slash, the delimiter is a slash, and the order is not that of the names.</remarks>
  public async Task<BlobListing> ListAsync(BlobListOptions options = null, CancellationToken cancellationToken = default)
  {
    if (names != null && options?.Delimiter is not (null or "/"))
      throw new ArgumentException("With encrypted names, the delimiter is a slash.", nameof(options));
    var page = await container.ListAsync(options == null ? null : new BlobListOptions
    {
      Prefix = StoredPrefix(options.Prefix), Delimiter = options.Delimiter, PageSize = options.PageSize, ContinuationToken = options.ContinuationToken
    }, cancellationToken).ConfigureAwait(false);
    return names == null ? page : new BlobListing([.. page.Blobs.Select(Reveal)], [.. page.Prefixes.Select(Reveal)], page.ContinuationToken);
  }

  BlobItem Reveal(BlobItem item) => item with { Name = Reveal(item.Name) };

  /// <inheritdoc/>
  /// <remarks>The items are as in <see cref="ListAsync"/>.</remarks>
  public async IAsyncEnumerable<BlobItem> EnumerateAsync(string prefix = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    await foreach (var item in container.EnumerateAsync(StoredPrefix(prefix), cancellationToken).ConfigureAwait(false))
      yield return Reveal(item);
  }

  /// <inheritdoc/>
  /// <remarks>The items are as in <see cref="ListAsync"/>.</remarks>
  public async IAsyncEnumerable<BlobVersionItem> EnumerateVersionsAsync(string prefix = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    await foreach (var item in container.EnumerateVersionsAsync(StoredPrefix(prefix), cancellationToken).ConfigureAwait(false))
      yield return item with { Name = Reveal(item.Name) };
  }

  /// <inheritdoc/>
  public async Task<BlobProperties> RestoreVersionAsync(string name, string versionTag, BlobConditions conditions = null, CancellationToken cancellationToken = default)
      => Reveal(await container.RestoreVersionAsync(Stored(name), versionTag, conditions, cancellationToken).ConfigureAwait(false), name);

  /// <inheritdoc/>
  public Task<bool> DeleteVersionAsync(string name, string versionTag, CancellationToken cancellationToken = default)
      => container.DeleteVersionAsync(Stored(name), versionTag, cancellationToken);

  /// <inheritdoc/>
  public Task<bool> DeleteAsync(string name, BlobConditions conditions = null, CancellationToken cancellationToken = default)
      => container.DeleteAsync(Stored(name), conditions, cancellationToken);

  /// <inheritdoc/>
  public Task<IReadOnlyList<bool>> DeleteManyAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(names);
    return DeleteManyAsync(names.Select(static name => new BlobDeletion(name)), cancellationToken);
  }

  /// <inheritdoc/>
  public async Task<IReadOnlyList<bool>> DeleteManyAsync(IEnumerable<BlobDeletion> blobs, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(blobs);
    if (names == null)
      return await container.DeleteManyAsync(blobs, cancellationToken).ConfigureAwait(false);
    var asked = new List<string>();
    try
    {
      return await container.DeleteManyAsync(blobs.Select(blob =>
      {
        asked.Add(blob.Name);
        // The batch refuses a blob without a name on its own.
        return blob with { Name = string.IsNullOrEmpty(blob.Name) ? blob.Name : Stored(blob.Name) };
      }), cancellationToken).ConfigureAwait(false);
    }
    catch (BlobDeleteManyException error)
    {
      throw new BlobDeleteManyException([.. error.Results.Select((result, index) => result with { Name = asked[index] })]);
    }
  }

  /// <inheritdoc/>
  public Task<BlobContainerStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => container.GetStatisticsAsync(cancellationToken);

  // Staged blobs, which have no name.

  /// <inheritdoc/>
  public async Task<BlobStage> StageAsync(Stream content, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(content);
    BlobNames.ValidateStage(options);
    var (seal, sealedOptions) = Seal(null, options);
    using var stream = new EncryptingStream(content, seal.ContentKey, 0);
    var stage = await container.StageAsync(stream, sealedOptions, cancellationToken).ConfigureAwait(false);
    return stage with { Properties = Reveal(stage.Properties, null, seal) };
  }

  /// <inheritdoc/>
  public async Task<BlobStage> StageAsync(ReadOnlyMemory<byte> content, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    BlobNames.ValidateStage(options);
    var (seal, sealedOptions) = Seal(null, options);
    using var stream = new EncryptingStream(content, seal.ContentKey, 0);
    var stage = await container.StageAsync(stream, sealedOptions, cancellationToken).ConfigureAwait(false);
    return stage with { Properties = Reveal(stage.Properties, null, seal) };
  }

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">The blob needs a key that was not given, or is not the one that was encrypted under this name.</exception>
  public Task<BlobDownload> DownloadAsync(BlobReference reference, BlobDownloadOptions options = null, CancellationToken cancellationToken = default)
      => DownloadAsync(null, options, request => container.DownloadAsync(reference, request, cancellationToken));

  /// <inheritdoc/>
  /// <exception cref="BlobDecryptionException">The blob needs a key that was not given, or is not the one that was encrypted under this name.</exception>
  public async Task<BlobProperties> GetPropertiesAsync(BlobReference reference, CancellationToken cancellationToken = default)
      => Reveal(await container.GetPropertiesAsync(reference, cancellationToken).ConfigureAwait(false), null);
}
