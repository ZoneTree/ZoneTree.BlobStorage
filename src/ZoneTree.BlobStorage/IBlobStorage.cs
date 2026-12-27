namespace ZoneTree.BlobStorage;

/// <summary>
/// Containers of named blobs on one server. By default, a named creator has all permissions.
/// Anonymous creation defaults to read and write access for everyone.
/// A request without the required permission fails with <see cref="UnauthorizedAccessException"/>.
/// A container can provide different permissions through <see cref="ObjectPermissions"/>.
/// </summary>
/// <remarks>
/// On a container, <see cref="BlobPermissions.Read"/> reads its blobs, staged blobs and earlier versions, their
/// properties, its listings, its properties and its statistics, and copies from it.
/// <see cref="BlobPermissions.Write"/> uploads, stages, appends, copies into, renames, restores and deletes its
/// blobs and their earlier versions. Write access alone does not grant read access, so
/// a principal that only writes cannot download or list. <see cref="BlobPermissions.Administer"/> sets its
/// versioning, quota, retention and permissions, reads its permissions, and deletes it. Opening or finding a
/// container needs any permission on it.
/// </remarks>
public interface IBlobStorage
{
  /// <summary>Waits for the shared write-ahead log to reach disk for all writes completed before this call.</summary>
  /// <remarks>Await the writes first. This covers all containers and does not make the writes atomic.</remarks>
  /// <exception cref="UnauthorizedAccessException">The connection is anonymous.</exception>
  Task SyncWalAsync(CancellationToken cancellationToken = default);

  /// <summary>Creates a container.</summary>
  /// <exception cref="ArgumentException">The name is empty or blank, too long, has control characters, or is not well-formed text.</exception>
  /// <exception cref="BlobContainerAlreadyExistsException">A container has the name.</exception>
  Task<IBlobContainer> CreateContainerAsync(string name, BlobContainerOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Opens a container the principal holds a permission on.</summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  Task<IBlobContainer> GetContainerAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>Opens a container, or creates it first with its options.</summary>
  /// <exception cref="ArgumentException">The name is empty or blank, too long, has control characters, or is not well-formed text.</exception>
  Task<IBlobContainer> GetOrCreateContainerAsync(string name, BlobContainerOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Deletes a container with its blobs, which the principal may administer; returns false if no container has the name.</summary>
  Task<bool> DeleteContainerAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>Reads the names of the containers the principal holds a permission on, in name order.</summary>
  Task<IReadOnlyList<string>> GetContainerNamesAsync(CancellationToken cancellationToken = default);

  /// <summary>Reads the settings of a container.</summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  Task<BlobContainerProperties> GetContainerPropertiesAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>
  /// Turns a container's versioning on or off: with it on, an overwrite or a delete keeps the version it replaces as an
  /// earlier version. The earlier versions kept stay when it turns off, until they are deleted.
  /// </summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  Task SetContainerVersioningAsync(string name, bool enabled, CancellationToken cancellationToken = default);

  /// <summary>
  /// Sets the bounds on what a container holds, or removes them for null. A bound below what the container holds
  /// takes effect at once: writes that would add to it fail, and the deletes that bring the container back under it go on.
  /// </summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  /// <exception cref="ArgumentOutOfRangeException">A bound is negative.</exception>
  Task SetContainerQuotaAsync(string name, BlobContainerQuota quota, CancellationToken cancellationToken = default);

  /// <summary>
  /// Sets what a container deletes by itself, or nothing for null, in place of the rules it had. The rules hold for
  /// what the container already keeps too: the next scheduled sweep deletes all that they let go. Only a blob that
  /// expires in a container with versioning can be restored.
  /// </summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The number of versions is negative, or a time is not positive.</exception>
  /// <exception cref="ArgumentException">There are too many expiration rules, or one has no prefix or one that no blob name can have.</exception>
  Task SetContainerRetentionAsync(string name, BlobContainerRetention retention, CancellationToken cancellationToken = default);

  /// <summary>Reads who may do what with a container.</summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  /// <exception cref="UnauthorizedAccessException">The principal may not administer the container.</exception>
  Task<ObjectPermissions> GetContainerPermissionsAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>
  /// Sets the permissions for all subsequent requests, including those on existing connections.
  /// </summary>
  /// <exception cref="BlobContainerNotFoundException">No container has the name.</exception>
  /// <exception cref="UnauthorizedAccessException">The principal may not administer the container.</exception>
  /// <exception cref="ArgumentException">A principal has no identity, or a permission is not defined.</exception>
  Task SetContainerPermissionsAsync(string name, ObjectPermissions permissions, CancellationToken cancellationToken = default);

  /// <summary>Reads server-wide storage statistics.</summary>
  Task<BlobServerStatistics> GetServerStatisticsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A container of blobs. A blob is a name with its bytes and properties. A write is visible to
/// every read and listing that follows it, and a blob is seen whole or not at all: an upload that
/// does not complete leaves the blob as it was. By default, power loss can undo recent writes.
/// Await <see cref="IBlobStorage.SyncWalAsync"/> after a batch to make it durable. Each request needs a
/// permission on the container, <see cref="BlobPermissions.Read"/> or <see cref="BlobPermissions.Write"/>, and one
/// the principal does not hold fails with <see cref="UnauthorizedAccessException"/>, also on a container it opened before.
/// </summary>
public interface IBlobContainer
{
  /// <summary>The container's name.</summary>
  string Name { get; }

  /// <summary>Uploads a blob from a stream, read to its end, and returns its properties.</summary>
  /// <exception cref="ArgumentException">The blob's name is empty, too long, or not well-formed text, or the options' content type or metadata is.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions do not hold.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<BlobProperties> UploadAsync(string name, Stream content, BlobUploadOptions options = null,
      CancellationToken cancellationToken = default);

  /// <summary>Uploads a blob from bytes, and returns its properties.</summary>
  /// <exception cref="ArgumentException">The blob's name is empty, too long, or not well-formed text, or the options' content type or metadata is.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions do not hold.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<BlobProperties> UploadAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions options = null,
      CancellationToken cancellationToken = default);

  /// <summary>
  /// Uploads many blobs, and returns their properties in the same order. Small blobs share requests, which is many times
  /// faster than an upload for each. The blobs are taken from the enumeration as the upload goes.
  /// </summary>
  /// <remarks>
  /// Each blob is stored on its own, as an upload of it alone would be: the batch is not atomic. A blob refused for its
  /// name, options, conditions, checksum or the container's quota was not stored, and keeps no other from being stored.
  /// Blobs are stored in no particular order, so name each only once.
  /// Any other failure ends the whole upload with its own exception, as a cancellation, a lost connection or a storage
  /// error does. Any of the blobs may then have been stored.
  /// </remarks>
  /// <exception cref="ArgumentNullException">The blobs are null.</exception>
  /// <exception cref="BlobUploadManyException">Some of the blobs were refused, and the others stored. It has the outcome of each.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<IReadOnlyList<BlobProperties>> UploadManyAsync(IEnumerable<BlobUploadContent> blobs, CancellationToken cancellationToken = default);

  /// <summary>
  /// Downloads a blob, or a range of its bytes: the properties of the version it reads, and its content
  /// as a stream, which reads that version even if the blob changes meanwhile.
  /// </summary>
  /// <exception cref="BlobNotFoundException">No blob has the name.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions do not hold.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The range starts past the blob's end.</exception>
  /// <exception cref="BlobCorruptionException">The stream's reads throw it for stored bytes that fail their checksums.</exception>
  Task<BlobDownload> DownloadAsync(string name, BlobDownloadOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Downloads many whole blobs, and returns them in the order of their names. Small blobs share replies, which is many
  /// times faster than a download for each. A large blob, or one made of parts or appends, opens as the enumeration
  /// reaches it. Blobs are read ahead of the caller, each as it was at some moment during the enumeration.
  /// </summary>
  /// <remarks>
  /// Dispose each download once it is read. A download stays readable after the enumeration moves on or ends.
  /// A name with no blob gives an item without a download.
  /// </remarks>
  /// <exception cref="ArgumentNullException">The names, or one of them, are null.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  /// <exception cref="BlobCorruptionException">A stream's reads throw it for stored bytes that fail their checksums.</exception>
  IAsyncEnumerable<BlobDownloadItem> DownloadManyAsync(IEnumerable<string> names, CancellationToken cancellationToken = default);

  /// <summary>
  /// Appends bytes to an append blob, and returns its properties. The first append creates
  /// the blob. Appends to one blob take turns, each read whole after the ones before it, and a download reads the blob
  /// as it was when the download opened. Each append changes the blob's version tag. A blob an upload stored takes no
  /// appends; an upload replaces an append blob.
  /// </summary>
  /// <exception cref="ArgumentException">The blob's name is empty, too long, or not well-formed text, or the options' content type or metadata is.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions or expected size do not hold, or the blob changed while the append was written.</exception>
  /// <exception cref="InvalidOperationException">The blob is not an append blob, or holds <see cref="BlobLimits.MaximumAppends"/> appends.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<BlobProperties> AppendAsync(string name, ReadOnlyMemory<byte> content, BlobAppendOptions options = null,
      CancellationToken cancellationToken = default);

  /// <summary>
  /// Appends a stream's bytes, read to its end, to an append blob, as <see cref="AppendAsync(string, ReadOnlyMemory{byte}, BlobAppendOptions, CancellationToken)"/>
  /// does; an append holds at most <see cref="BlobLimits.MaximumPartSize"/> bytes.
  /// </summary>
  /// <exception cref="ArgumentException">The blob's name is empty, too long, or not well-formed text, the options' content type or metadata is, or the stream holds more than an append does.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions or expected size do not hold, or the blob changed while the append was written.</exception>
  /// <exception cref="InvalidOperationException">The blob is not an append blob, or holds <see cref="BlobLimits.MaximumAppends"/> appends.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<BlobProperties> AppendAsync(string name, Stream content, BlobAppendOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Copies a blob of this container, or of another the options name, to a blob of this container, and returns the
  /// copy's properties. The server copies the bytes locally. The copy
  /// is a new version, made of parts or appends as its source is, with the source's content type and metadata unless the
  /// options give others; the blob it replaces is kept as an earlier version while the container keeps them.
  /// </summary>
  /// <exception cref="ArgumentException">A name breaks the rules of blob names, or the options' content type or metadata does.</exception>
  /// <exception cref="BlobNotFoundException">No blob has the source's name, or it has no version with the options' tag.</exception>
  /// <exception cref="BlobContainerNotFoundException">No container has the source's container's name.</exception>
  /// <exception cref="BlobConditionFailedException">The source's or the destination's conditions do not hold.</exception>
  Task<BlobProperties> CopyAsync(string sourceName, string destinationName, BlobCopyOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Renames a blob, if the conditions hold for it and the destination's for the blob the new name has, which the rename
  /// replaces, kept as an earlier version while the container keeps them. Only the blob's record moves; its bytes stay
  /// where they are, and its version tag stays. A blob is under one name or the other, and a rename a crash interrupts is
  /// finished when the container's records open again. The earlier versions of the old name stay under it, and while
  /// the container keeps them, a delete marker follows them there, as a delete's does.
  /// </summary>
  /// <exception cref="ArgumentException">A name breaks the rules of blob names, or the two are the same.</exception>
  /// <exception cref="BlobNotFoundException">No blob has the name.</exception>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  Task<BlobProperties> RenameAsync(string name, string newName, BlobConditions conditions = null, BlobConditions destinationConditions = null,
      CancellationToken cancellationToken = default);

  /// <summary>Reads a blob's properties.</summary>
  /// <exception cref="BlobNotFoundException">No blob has the name.</exception>
  Task<BlobProperties> GetPropertiesAsync(string name, CancellationToken cancellationToken = default);

  /// <summary>Reads the properties of a version of a blob, its current one or an earlier one, by its tag.</summary>
  /// <exception cref="BlobNotFoundException">The blob has no version with the tag, or the version is a delete marker.</exception>
  Task<BlobProperties> GetPropertiesAsync(string name, string versionTag, CancellationToken cancellationToken = default);

  /// <summary>
  /// Enumerates the versions of the blobs whose names start with a prefix, in name order: each name's current version
  /// first, then its earlier versions and delete markers, newest first.
  /// </summary>
  IAsyncEnumerable<BlobVersionItem> EnumerateVersionsAsync(string prefix = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Makes an earlier version of a blob its current one again, if the conditions hold for the blob as it is, and
  /// returns its properties: the version it replaces is kept as an earlier one while the container keeps them.
  /// </summary>
  /// <exception cref="BlobNotFoundException">The blob has no earlier version with the tag.</exception>
  /// <exception cref="ArgumentException">The version is a delete marker.</exception>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  Task<BlobProperties> RestoreVersionAsync(string name, string versionTag, BlobConditions conditions = null,
      CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes an earlier version of a blob, or a delete marker, for good; returns false if the blob has no earlier
  /// version with the tag. Its bytes go once no download reads them.
  /// </summary>
  /// <exception cref="ArgumentException">The tag is the blob's current version's, which <see cref="DeleteAsync"/> removes.</exception>
  Task<bool> DeleteVersionAsync(string name, string versionTag, CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes a blob; returns false if no blob has the name. While the container keeps earlier versions, the version
  /// deleted is kept as one, with a delete marker after it.
  /// </summary>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  Task<bool> DeleteAsync(string name, BlobConditions conditions = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes many blobs, and returns for each, in the same order, whether it was deleted: false if no blob has the name.
  /// Deletes share requests, which is many times faster than a delete for each. The names are taken from the
  /// enumeration as the delete goes.
  /// </summary>
  /// <remarks>
  /// Each blob is deleted on its own, as <see cref="DeleteAsync"/> would: the batch is not atomic. A delete refused for
  /// its name leaves its blob, and keeps no other from being deleted. Blobs are deleted in no particular order, so name
  /// each only once. Any other failure ends the whole delete with its own exception, as a cancellation, a lost
  /// connection or a storage error does. Any of the blobs may then have been deleted.
  /// </remarks>
  /// <exception cref="ArgumentNullException">The names are null.</exception>
  /// <exception cref="BlobDeleteManyException">Some of the deletes were refused, and the others done. It has the outcome of each.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<IReadOnlyList<bool>> DeleteManyAsync(IEnumerable<string> names, CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes many blobs, each if its own conditions hold, as <see cref="DeleteManyAsync(IEnumerable{string}, CancellationToken)"/>
  /// does. A condition that does not hold refuses its delete alone.
  /// </summary>
  /// <exception cref="ArgumentNullException">The blobs are null.</exception>
  /// <exception cref="BlobDeleteManyException">Some of the deletes were refused, and the others done. It has the outcome of each.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<IReadOnlyList<bool>> DeleteManyAsync(IEnumerable<BlobDeletion> blobs, CancellationToken cancellationToken = default);

  /// <summary>
  /// Lists the blobs in name order, by the names' Unicode code points, a page at a time: those whose names start with
  /// a prefix, and with a delimiter, the prefixes up to the next delimiter in place of the blobs under them.
  /// </summary>
  /// <exception cref="ArgumentException">The page size is out of range, or the continuation token is not one a listing gave.</exception>
  Task<BlobListing> ListAsync(BlobListOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Enumerates every blob whose name starts with a prefix, in name order.</summary>
  IAsyncEnumerable<BlobItem> EnumerateAsync(string prefix = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Begins an upload of a blob in parts, which lasts until it completes or is aborted, across restarts and
  /// connections. The options' conditions are checked now, and again as it completes.
  /// </summary>
  /// <exception cref="ArgumentException">The blob's name is empty, too long, or not well-formed text, or the options' content type or metadata is.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions do not hold.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<IBlobUpload> BeginUploadAsync(string name, BlobUploadOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Resumes an upload in parts by its id.</summary>
  /// <exception cref="BlobUploadNotFoundException">No upload has the id: it completed, was aborted, or never began.</exception>
  Task<IBlobUpload> ResumeUploadAsync(string id, CancellationToken cancellationToken = default);

  /// <summary>Enumerates the uploads in parts that neither completed nor were aborted, of blobs whose names start with a prefix.</summary>
  IAsyncEnumerable<BlobUploadItem> EnumerateUploadsAsync(string prefix = null, CancellationToken cancellationToken = default);

  /// <summary>Reads the container's storage.</summary>
  Task<BlobContainerStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Stages a blob from a stream. The reference remains readable until the stage expires.
  /// </summary>
  /// <exception cref="ArgumentException">The options have conditions, or their content type or metadata breaks the rules.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<BlobStage> StageAsync(Stream content, BlobUploadOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Stages a blob from bytes, as <see cref="StageAsync(Stream, BlobUploadOptions, CancellationToken)"/> does.</summary>
  /// <exception cref="ArgumentException">The options have conditions, or their content type or metadata breaks the rules.</exception>
  /// <exception cref="BlobContainerNotFoundException">The container was deleted.</exception>
  Task<BlobStage> StageAsync(ReadOnlyMemory<byte> content, BlobUploadOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Downloads a staged blob, or a range of its bytes, by its reference.</summary>
  /// <exception cref="ArgumentException">The reference is of another container.</exception>
  /// <exception cref="BlobNotFoundException">No blob has the reference.</exception>
  /// <exception cref="BlobConditionFailedException">The options' conditions do not hold.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The range starts past the blob's end.</exception>
  /// <exception cref="BlobCorruptionException">The stream's reads throw it for stored bytes that fail their checksums.</exception>
  Task<BlobDownload> DownloadAsync(BlobReference reference, BlobDownloadOptions options = null, CancellationToken cancellationToken = default);

  /// <summary>Reads the properties of a staged blob by its reference.</summary>
  /// <exception cref="ArgumentException">The reference is of another container.</exception>
  /// <exception cref="BlobNotFoundException">No blob has the reference.</exception>
  Task<BlobProperties> GetPropertiesAsync(BlobReference reference, CancellationToken cancellationToken = default);
}
