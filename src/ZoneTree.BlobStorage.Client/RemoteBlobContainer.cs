using System.Runtime.CompilerServices;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class RemoteBlobContainer : IBlobContainer
{
  readonly RemoteBlobWriter Writer;

  internal RemoteBlobContainer(ZoneTreeBlobClient storage, long id, string name)
  {
    Storage = storage;
    Id = id;
    Target = WireTarget.Id(id);
    Name = name;
    Writer = new RemoteBlobWriter(this);
  }

  internal ZoneTreeBlobClient Storage { get; }

  internal long Id { get; }

  /// <summary>The container, as the calls that act on it name it first.</summary>
  internal WireMessage<long> Target { get; }

  internal ZoneTreeBlobClient Records => Storage;

  public string Name { get; }

  internal Task<TReply> CallAsync<TRequest, TReply>(WireCall<TRequest, TReply> call, TRequest fields, CancellationToken cancellationToken)
      => Records.CallAsync(call, Target, fields, cancellationToken);

  static void Validate(string name, BlobUploadOptions options)
  {
    BlobNames.ValidateBlob(name);
    BlobNames.ValidateUpload(options);
  }

  public async Task<BlobProperties> UploadAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions options = null,
      CancellationToken cancellationToken = default)
  {
    Validate(name, options);
    return (await Writer.WriteAsync(name, content, options, cancellationToken).ConfigureAwait(false)).Properties;
  }

  public async Task<BlobProperties> UploadAsync(string name, Stream content, BlobUploadOptions options = null,
      CancellationToken cancellationToken = default)
  {
    Validate(name, options);
    ArgumentNullException.ThrowIfNull(content);
    return (await Writer.WriteAsync(name, content, options, cancellationToken).ConfigureAwait(false)).Properties;
  }

  public Task<IReadOnlyList<BlobProperties>> UploadManyAsync(IEnumerable<BlobUploadContent> blobs, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(blobs);
    return new BlobBatchWriter(this, null).WriteAsync(blobs, cancellationToken);
  }

  /// <summary>Uploads many blobs, each changed on its way.</summary>
  internal Task<IReadOnlyList<BlobProperties>> UploadManyAsync(IEnumerable<BlobUploadContent> blobs, BlobBatchConversion conversion, CancellationToken cancellationToken)
      => new BlobBatchWriter(this, conversion).WriteAsync(blobs, cancellationToken);

  public async Task<BlobProperties> CopyAsync(string sourceName, string destinationName, BlobCopyOptions options = null,
      CancellationToken cancellationToken = default)
  {
    BlobNames.ValidateBlob(sourceName);
    BlobNames.ValidateBlob(destinationName);
    if (options != null)
    {
      BlobNames.ValidateUpload(new BlobUploadOptions { ContentType = options.ContentType, Metadata = options.Metadata });
      if (options.SourceContainer != null)
        BlobNames.ValidateContainer(options.SourceContainer);
    }
    // The server copies the bytes before replying.
    return await CallAsync(WireBlobCalls.Copy, (options?.SourceContainer, sourceName, options?.SourceVersionTag, options?.SourceConditions,
        destinationName, options?.Conditions, options?.ContentType, options?.Metadata), cancellationToken).ConfigureAwait(false);
  }

  public Task<BlobProperties> RenameAsync(string name, string newName, BlobConditions conditions = null,
      BlobConditions destinationConditions = null, CancellationToken cancellationToken = default)
      => RenameAsync(name, newName, conditions, destinationConditions, metadata: null, cancellationToken);

  /// <summary>Renames a blob, and replaces its metadata in the same change unless they are null.</summary>
  internal async Task<BlobProperties> RenameAsync(string name, string newName, BlobConditions conditions, BlobConditions destinationConditions,
      IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
  {
    BlobNames.ValidateBlob(name);
    BlobNames.ValidateBlob(newName);
    return await CallAsync(WireBlobCalls.Rename, (name, newName, conditions, destinationConditions, metadata), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Replaces the metadata of a version of a blob, whose bytes and tag stay; false if the blob has no such version.</summary>
  internal Task<bool> SetMetadataAsync(string name, string versionTag, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
      => CallAsync(WireBlobCalls.SetMetadata, (name, versionTag, metadata), cancellationToken);

  static void ValidateAppend(string name, BlobAppendOptions options)
  {
    BlobNames.ValidateBlob(name);
    if (options == null)
      return;
    BlobNames.ValidateUpload(new BlobUploadOptions { ContentType = options.ContentType, Metadata = options.Metadata });
    if (options.ExpectedSize is < 0)
      throw new ArgumentOutOfRangeException(nameof(options), options.ExpectedSize, "An append expects a size of zero or more.");
  }

  public async Task<BlobProperties> AppendAsync(string name, ReadOnlyMemory<byte> content, BlobAppendOptions options = null,
      CancellationToken cancellationToken = default)
  {
    ValidateAppend(name, options);
    return await Writer.AppendAsync(name, content, options, cancellationToken).ConfigureAwait(false);
  }

  public async Task<BlobProperties> AppendAsync(string name, Stream content, BlobAppendOptions options = null,
      CancellationToken cancellationToken = default)
  {
    ValidateAppend(name, options);
    ArgumentNullException.ThrowIfNull(content);
    return await Writer.AppendAsync(name, content, options, cancellationToken).ConfigureAwait(false);
  }

  public async Task<BlobStage> StageAsync(ReadOnlyMemory<byte> content, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    BlobNames.ValidateStage(options);
    return StageOf(await Writer.WriteAsync(null, content, options, cancellationToken).ConfigureAwait(false));
  }

  public async Task<BlobStage> StageAsync(Stream content, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    BlobNames.ValidateStage(options);
    ArgumentNullException.ThrowIfNull(content);
    return StageOf(await Writer.WriteAsync(null, content, options, cancellationToken).ConfigureAwait(false));
  }

  static BlobStage StageOf((BlobProperties Properties, long ExpiresTicks) written)
      => new(written.Properties.Reference ?? throw new InvalidDataException("A staged blob came back without its reference."),
          written.Properties, new DateTimeOffset(written.ExpiresTicks, TimeSpan.Zero));

  /// <summary>The id of a staged blob of this container that a reference names.</summary>
  /// <exception cref="ArgumentException">The reference is of another container.</exception>
  Guid StageIdOf(BlobReference reference)
  {
    ArgumentNullException.ThrowIfNull(reference);
    if (reference.Container != Name)
      throw new ArgumentException($"The reference is of container '{reference.Container}', not '{Name}'.", nameof(reference));
    return Guid.ParseExact(reference.Id, "N");
  }

  public async Task<BlobDownload> DownloadAsync(BlobReference reference, BlobDownloadOptions options = null, CancellationToken cancellationToken = default)
  {
    var id = StageIdOf(reference);
    var (offset, length) = RangeOf(options);
    var lease = Guid.NewGuid();
    var layout = await Storage.OpenDownloadAsync(WireBlobCalls.DownloadStage, Target, (id, offset, length, options?.Conditions, lease), cancellationToken)
        .ConfigureAwait(false);
    return Download(reference.ToString(), layout, lease);
  }

  public async Task<BlobProperties> GetPropertiesAsync(BlobReference reference, CancellationToken cancellationToken = default)
      => await CallAsync(WireBlobCalls.HeadStage, StageIdOf(reference), cancellationToken).ConfigureAwait(false);

  /// <summary>The first byte and the length a download's options read; -1 for every byte from the first on.</summary>
  static (long Offset, long Length) RangeOf(BlobDownloadOptions options)
  {
    var offset = options?.Offset ?? 0;
    ArgumentOutOfRangeException.ThrowIfNegative(offset, nameof(options));
    if (options?.Length is < 0)
      throw new ArgumentOutOfRangeException(nameof(options), options.Length, "A download reads a length of zero or more.");
    return (offset, options?.Length ?? -1);
  }

  BlobDownload Download(string name, BlobLayout layout, Guid lease)
      => new(layout.Properties, layout.Offset, layout.Length, BlobContentStream.Open(this, name, layout, lease));

  public async Task<IBlobUpload> BeginUploadAsync(string name, BlobUploadOptions options = null, CancellationToken cancellationToken = default)
  {
    Validate(name, options);
    return await Writer.BeginUploadAsync(name, options, ephemeral: false, cancellationToken).ConfigureAwait(false);
  }

  public async Task<IBlobUpload> ResumeUploadAsync(string id, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(id);
    return new RemoteBlobUpload(this, await CallAsync(WireBlobCalls.GetUpload, id, cancellationToken).ConfigureAwait(false));
  }

  public async IAsyncEnumerable<BlobUploadItem> EnumerateUploadsAsync(string prefix = null,
      [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    string token = null;
    do
    {
      var (items, next) = await CallAsync(WireBlobCalls.ListUploads, (prefix, token), cancellationToken).ConfigureAwait(false);
      foreach (var item in items)
        yield return item;
      token = next;
    }
    while (token != null);
  }

  public async Task<BlobDownload> DownloadAsync(string name, BlobDownloadOptions options = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    var (offset, length) = RangeOf(options);
    var lease = Guid.NewGuid();
    var layout = await Storage.OpenDownloadAsync(WireBlobCalls.Download, Target,
        (name, options?.VersionTag, offset, length, options?.Conditions, lease), cancellationToken).ConfigureAwait(false);
    return Download(name, layout, lease);
  }

  public IAsyncEnumerable<BlobDownloadItem> DownloadManyAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(names);
    return new BlobBatchReader(this).ReadAsync(names, cancellationToken);
  }

  public async Task<BlobProperties> GetPropertiesAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    return await CallAsync(WireBlobCalls.Head, name, cancellationToken).ConfigureAwait(false);
  }

  public async Task<BlobProperties> GetPropertiesAsync(string name, string versionTag, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(versionTag);
    return await CallAsync(WireBlobCalls.HeadVersion, (name, versionTag), cancellationToken).ConfigureAwait(false);
  }

  public async IAsyncEnumerable<BlobVersionItem> EnumerateVersionsAsync(string prefix = null,
      [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    string token = null;
    do
    {
      var (items, next) = await CallAsync(WireBlobCalls.ListVersions, (prefix, token, BlobListOptions.MaximumPageSize), cancellationToken)
          .ConfigureAwait(false);
      foreach (var item in items)
        yield return item;
      token = next;
    }
    while (token != null);
  }

  public async Task<BlobProperties> RestoreVersionAsync(string name, string versionTag, BlobConditions conditions = null,
      CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(versionTag);
    return await CallAsync(WireBlobCalls.RestoreVersion, (name, versionTag, conditions), cancellationToken).ConfigureAwait(false);
  }

  public async Task<bool> DeleteVersionAsync(string name, string versionTag, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(versionTag);
    return await CallAsync(WireBlobCalls.DeleteVersion, (name, versionTag), cancellationToken).ConfigureAwait(false);
  }

  public async Task<bool> DeleteAsync(string name, BlobConditions conditions = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(name);
    return await CallAsync(WireBlobCalls.Delete, (name, conditions), cancellationToken).ConfigureAwait(false);
  }

  public Task<IReadOnlyList<bool>> DeleteManyAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(names);
    return DeleteManyAsync(names.Select(name => new BlobDeletion(name)), cancellationToken);
  }

  public Task<IReadOnlyList<bool>> DeleteManyAsync(IEnumerable<BlobDeletion> blobs, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(blobs);
    return new BlobBatchDeleter(this).DeleteAsync(blobs, cancellationToken);
  }

  public async Task<BlobListing> ListAsync(BlobListOptions options = null, CancellationToken cancellationToken = default)
  {
    options ??= new BlobListOptions();
    ArgumentOutOfRangeException.ThrowIfLessThan(options.PageSize, 1, nameof(options));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(options.PageSize, BlobListOptions.MaximumPageSize, nameof(options));
    return await CallAsync(WireBlobCalls.List, (options.Prefix, options.Delimiter, options.PageSize, options.ContinuationToken), cancellationToken)
        .ConfigureAwait(false);
  }

  public async IAsyncEnumerable<BlobItem> EnumerateAsync(string prefix = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    string token = null;
    do
    {
      var page = await ListAsync(new BlobListOptions { Prefix = prefix, PageSize = BlobListOptions.MaximumPageSize, ContinuationToken = token },
          cancellationToken).ConfigureAwait(false);
      foreach (var item in page.Blobs)
        yield return item;
      token = page.ContinuationToken;
    }
    while (token != null);
  }

  public async Task<BlobContainerStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
      => await CallAsync(WireBlobCalls.ContainerStatistics, default, cancellationToken).ConfigureAwait(false);
}
