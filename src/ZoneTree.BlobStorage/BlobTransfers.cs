namespace ZoneTree.BlobStorage;

/// <summary>How a blob is uploaded.</summary>
public sealed class BlobUploadOptions
{
  /// <summary>The blob's content type; null for none.</summary>
  public string ContentType { get; init; }

  /// <summary>The blob's metadata: nonempty names, and values, of well-formed text.</summary>
  public IReadOnlyDictionary<string, string> Metadata { get; init; }

  /// <summary>The conditions the upload holds to; null for none.</summary>
  public BlobConditions Conditions { get; init; }
}

/// <summary>A blob of a batch upload.</summary>
/// <param name="Name">The blob's name.</param>
/// <param name="Content">The blob's bytes, which stay as they are until the batch upload ends.</param>
/// <param name="Options">How the blob is uploaded; null for the defaults.</param>
public readonly record struct BlobUploadContent(string Name, ReadOnlyMemory<byte> Content, BlobUploadOptions Options = null);

/// <summary>What became of a blob of a batch upload.</summary>
/// <param name="Name">The blob's name.</param>
/// <param name="Properties">The properties of the blob stored; null if it was not.</param>
/// <param name="Error">Why the blob was refused and not stored, as <see cref="IBlobContainer.UploadAsync(string, ReadOnlyMemory{byte}, BlobUploadOptions, CancellationToken)"/> would throw it; null if it was.</param>
public readonly record struct BlobUploadResult(string Name, BlobProperties Properties, Exception Error);

/// <summary>A blob a batch delete deletes.</summary>
/// <param name="Name">The blob's name.</param>
/// <param name="Conditions">The conditions the delete holds to; null for none.</param>
public readonly record struct BlobDeletion(string Name, BlobConditions Conditions = null);

/// <summary>What became of a blob of a batch delete.</summary>
/// <param name="Name">The blob's name.</param>
/// <param name="Deleted">Whether the blob was deleted; false if no blob had the name, or for an error.</param>
/// <param name="Error">Why the delete was refused and the blob stays, as <see cref="IBlobContainer.DeleteAsync"/> would throw it; null if it was not.</param>
public readonly record struct BlobDeletionResult(string Name, bool Deleted, Exception Error);

/// <summary>How bytes are appended to an append blob.</summary>
public sealed class BlobAppendOptions
{
  /// <summary>The content type of a blob the append creates; null for none. An append to a blob that exists keeps its own.</summary>
  public string ContentType { get; init; }

  /// <summary>The metadata of a blob the append creates. An append to a blob that exists keeps its own.</summary>
  public IReadOnlyDictionary<string, string> Metadata { get; init; }

  /// <summary>The conditions the append holds to, against the blob's version tag, which each append changes; null for none.</summary>
  public BlobConditions Conditions { get; init; }

  /// <summary>
  /// The size the blob has before the append, zero for one that does not exist, so a writer appends only where it
  /// expects to; null for any size.
  /// </summary>
  public long? ExpectedSize { get; init; }
}

/// <summary>How a blob is copied, and what of it.</summary>
public sealed class BlobCopyOptions
{
  /// <summary>The name of the container the source blob is in; null for the container the copy goes to.</summary>
  public string SourceContainer { get; init; }

  /// <summary>The tag of the source's version the copy reads, the current one or an earlier one; null for the current one.</summary>
  public string SourceVersionTag { get; init; }

  /// <summary>The conditions the source holds to; null for none.</summary>
  public BlobConditions SourceConditions { get; init; }

  /// <summary>The conditions the blob the copy replaces holds to; null for none.</summary>
  public BlobConditions Conditions { get; init; }

  /// <summary>The copy's content type; null for the source's.</summary>
  public string ContentType { get; init; }

  /// <summary>The copy's metadata; null for the source's.</summary>
  public IReadOnlyDictionary<string, string> Metadata { get; init; }
}

/// <summary>What a download reads.</summary>
public sealed class BlobDownloadOptions
{
  /// <summary>The first byte it reads.</summary>
  public long Offset { get; init; }

  /// <summary>How many bytes it reads at most; null for every byte from the offset on.</summary>
  public long? Length { get; init; }

  /// <summary>The tag of the version it reads, the current one or an earlier one; null for the current version.</summary>
  public string VersionTag { get; init; }

  /// <summary>The conditions the download holds to; null for none.</summary>
  public BlobConditions Conditions { get; init; }
}

/// <summary>A blob of a batch download.</summary>
/// <param name="Name">The name asked for.</param>
/// <param name="Download">The blob's download, which the caller disposes; null if no blob has the name.</param>
public readonly record struct BlobDownloadItem(string Name, BlobDownload Download);

/// <summary>
/// A download of a blob: the properties of the version it reads, the range of bytes it reads, and the
/// stream of those bytes. Disposing it closes the stream.
/// </summary>
public sealed class BlobDownload(BlobProperties properties, long offset, long length, Stream content) : IAsyncDisposable, IDisposable
{
  /// <summary>The properties of the version the download reads.</summary>
  public BlobProperties Properties { get; } = properties;

  /// <summary>The first byte the stream reads.</summary>
  public long Offset { get; } = offset;

  /// <summary>How many bytes the stream reads.</summary>
  public long Length { get; } = length;

  /// <summary>The bytes of the range, read at the reader's pace.</summary>
  public Stream Content { get; } = content;

  /// <inheritdoc/>
  public ValueTask DisposeAsync() => Content.DisposeAsync();

  /// <inheritdoc/>
  public void Dispose() => Content.Dispose();
}
