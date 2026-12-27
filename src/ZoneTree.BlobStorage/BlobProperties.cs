namespace ZoneTree.BlobStorage;

/// <summary>The properties of a version of a blob.</summary>
/// <param name="Container">The container's name.</param>
/// <param name="Name">The blob's name; null for a blob that has a <see cref="Reference"/> in its place.</param>
/// <param name="Size">The blob's length in bytes.</param>
/// <param name="VersionTag">A tag that each upload of the blob changes, for conditional requests.</param>
/// <param name="ContentType">The content type the upload gave; null when it gave none.</param>
/// <param name="Checksum">
/// The checksum of the blob's bytes, as 16 hexadecimal digits; for a blob an upload committed from parts, the
/// checksum of its parts' checksums, a hyphen, and the count of its parts.
/// </param>
/// <param name="CreatedAt">When the blob was first uploaded under its name; an overwrite keeps it.</param>
/// <param name="LastModified">When this version was uploaded.</param>
/// <param name="Metadata">The metadata the upload gave; empty when it gave none.</param>
public sealed record BlobProperties(
    string Container, string Name, long Size, string VersionTag, string ContentType, string Checksum,
    DateTimeOffset CreatedAt, DateTimeOffset LastModified, IReadOnlyDictionary<string, string> Metadata)
{
  /// <summary>The reference of a staged blob, which has no name; null for a blob with a name.</summary>
  public BlobReference Reference { get; init; }

  /// <summary>Whether the blob is an append blob, whose bytes its appends add to.</summary>
  public bool IsAppendBlob { get; init; }
}

/// <summary>
/// The conditions a request holds to: with <see cref="IfMatch"/>, the blob exists with that version
/// tag, or exists at all for <c>*</c>; with <see cref="IfNoneMatch"/>, the blob does not exist with that
/// version tag, or does not exist at all for <c>*</c>.
/// </summary>
public sealed record BlobConditions(string IfMatch = null, string IfNoneMatch = null)
{
  /// <summary>The tag that stands for any version.</summary>
  public const string AnyVersion = "*";

  /// <summary>Holds while no blob has the name, for an upload that only creates.</summary>
  public static BlobConditions CreateOnly { get; } = new(IfNoneMatch: AnyVersion);

  /// <summary>Holds while the blob has the version tag, for an update that replaces only what it read.</summary>
  public static BlobConditions IfVersion(string versionTag)
  {
    ArgumentNullException.ThrowIfNull(versionTag);
    return new(IfMatch: versionTag);
  }
}

/// <summary>How a container is created.</summary>
public sealed class BlobContainerOptions
{
  /// <summary>Whether backups leave the container out, as for blobs that can be made again.</summary>
  public bool ExcludedFromBackups { get; init; }

  /// <summary>
  /// Whether the container keeps the versions an overwrite or a delete replaces, as earlier versions of the blob that
  /// read, restore and are deleted one by one; a delete keeps a delete marker after the version it removed.
  /// </summary>
  public bool Versioning { get; init; }

  /// <summary>The bounds on what the container holds; null for none.</summary>
  public BlobContainerQuota Quota { get; init; }

  /// <summary>What the container deletes by itself; null for nothing.</summary>
  public BlobContainerRetention Retention { get; init; }

  /// <summary>Grants for the container. Defaults to private for a named creator or shared read and write for anonymous creation.</summary>
  public ObjectPermissions Permissions { get; init; }
}

/// <summary>
/// Bounds on what a container holds. A write that would take the container past one fails with a
/// <see cref="BlobQuotaExceededException"/>, and changes no blob; a write that adds nothing a bound counts, and every
/// delete, goes on. Each bound holds exactly, however many writes run at once.
/// </summary>
public sealed record BlobContainerQuota
{
  /// <summary>
  /// The most bytes the container holds: those of its blobs, staged ones among them, of their earlier versions, and of
  /// the parts of its uploads that have not completed or been aborted. Null for no bound.
  /// </summary>
  public long? MaximumBytes { get; init; }

  /// <summary>The most blobs the container holds, staged ones among them, without their earlier versions. Null for no bound.</summary>
  public long? MaximumBlobs { get; init; }

  /// <summary>Checks the bounds.</summary>
  /// <exception cref="ArgumentOutOfRangeException">A bound is negative.</exception>
  public void Validate()
  {
    if (MaximumBytes is < 0)
      throw new ArgumentOutOfRangeException(nameof(MaximumBytes), MaximumBytes, "A container holds zero bytes or more.");
    if (MaximumBlobs is < 0)
      throw new ArgumentOutOfRangeException(nameof(MaximumBlobs), MaximumBlobs, "A container holds zero blobs or more.");
  }
}

/// <summary>
/// What a container deletes by itself: blobs past an age, their earlier versions past a number or an age, and the
/// uploads in parts that nobody goes on with. The server applies the rules in its scheduled sweeps, so what a rule lets
/// go can stay until the next one.
/// </summary>
public sealed record BlobContainerRetention
{
  internal const int MaximumExpirationRules = 100;

  /// <summary>
  /// Which blobs are deleted at which age; empty for none, and null sets none. A blob goes as soon as any of the rules
  /// lets it go, as a delete by name removes it: with versioning, it becomes an earlier version that can be restored.
  /// Staged blobs are not affected.
  /// </summary>
  public IReadOnlyList<BlobExpirationRule> Expiration { get; init => field = [.. value ?? []]; } = [];

  /// <summary>
  /// The most earlier versions each blob keeps, the newest ones; zero keeps none, and null sets no such rule. Delete
  /// markers do not count, so a deleted blob keeps as many versions to restore. A marker goes once that many versions
  /// are newer than it.
  /// </summary>
  public long? MaximumVersions { get; init; }

  /// <summary>
  /// How long an earlier version or a delete marker stays, from when an overwrite or a delete replaced the version, not
  /// from its upload. Null sets no such rule. A version goes as soon as either rule lets it go.
  /// </summary>
  public TimeSpan? MaximumVersionAge { get; init; }

  /// <summary>
  /// How long an upload in parts stays without a new part, from its start or the last part it stored, before it is
  /// aborted. A part counts once the server has stored all of it. Null sets no such rule.
  /// </summary>
  public TimeSpan? MaximumUploadIdleTime { get; init; }

  /// <summary>Whether no rule is set.</summary>
  internal bool IsEmpty => MaximumVersions == null && MaximumVersionAge == null && MaximumUploadIdleTime == null && Expiration.Count == 0;

  /// <summary>Checks the rules.</summary>
  /// <exception cref="ArgumentOutOfRangeException">The number of versions is negative, or a time is not positive.</exception>
  /// <exception cref="ArgumentException">There are more than 100 expiration rules, or one has no prefix or one that no blob name can have.</exception>
  public void Validate()
  {
    if (Expiration.Count > MaximumExpirationRules)
      throw new ArgumentException($"A container has at most {MaximumExpirationRules} expiration rules.", nameof(Expiration));
    foreach (var rule in Expiration)
    {
      if (rule == null)
        throw new ArgumentException("An expiration rule is null.", nameof(Expiration));
      rule.Validate();
    }
    if (MaximumVersions is < 0)
      throw new ArgumentOutOfRangeException(nameof(MaximumVersions), MaximumVersions, "A blob keeps zero earlier versions or more.");
    if (MaximumVersionAge <= TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(MaximumVersionAge), MaximumVersionAge, "Earlier versions stay for a positive time.");
    if (MaximumUploadIdleTime <= TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(MaximumUploadIdleTime), MaximumUploadIdleTime, "Idle uploads stay for a positive time.");
  }

  /// <summary>Whether another retention has the same rules, with the expiration rules in the same order.</summary>
  public bool Equals(BlobContainerRetention other)
      => other is not null && MaximumVersions == other.MaximumVersions && MaximumVersionAge == other.MaximumVersionAge &&
          MaximumUploadIdleTime == other.MaximumUploadIdleTime && Expiration.SequenceEqual(other.Expiration);

  /// <inheritdoc/>
  public override int GetHashCode() => HashCode.Combine(MaximumVersions, MaximumVersionAge, MaximumUploadIdleTime, Expiration.Count);
}

/// <summary>Deletes the blobs whose names start with a prefix once they reach an age.</summary>
public sealed record BlobExpirationRule
{
  /// <summary>
  /// What the names of the blobs start with, such as <c>temp/</c>. It matches as text, so <c>temp</c> covers
  /// <c>template.txt</c> too. It must be set; an empty prefix covers every blob of the container.
  /// </summary>
  public string Prefix { get; init; }

  /// <summary>
  /// How long a blob stays after its <see cref="BlobProperties.LastModified"/>, which an upload, a copy or an append
  /// sets. A rename or a restore keeps it, so the next sweep can delete the blob again.
  /// </summary>
  public TimeSpan MaximumAge { get; init; }

  /// <summary>Checks the rule.</summary>
  /// <exception cref="ArgumentOutOfRangeException">The age is not positive.</exception>
  /// <exception cref="ArgumentException">The prefix is null, or no blob name can start with it.</exception>
  public void Validate()
  {
    if (Prefix == null)
      throw new ArgumentException("An expiration rule needs a prefix. An empty one covers every blob of the container.", nameof(Prefix));
    if (Prefix.Length != 0 && !BlobNames.IsBlob(Prefix))
      throw new ArgumentException($"An expiration prefix must be well-formed text of at most {BlobNames.MaximumBlobLength} characters.", nameof(Prefix));
    if (MaximumAge <= TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(MaximumAge), MaximumAge, "Blobs stay for a positive time.");
  }
}

/// <summary>A container and its settings.</summary>
/// <param name="Name">The container's name.</param>
/// <param name="ExcludedFromBackups">Whether backups leave it out.</param>
/// <param name="Versioning">Whether it keeps the versions an overwrite or a delete replaces.</param>
/// <param name="Quota">The bounds on what it holds; null for none.</param>
/// <param name="Retention">What it deletes by itself; null for nothing.</param>
public sealed record BlobContainerProperties(string Name, bool ExcludedFromBackups, bool Versioning,
    BlobContainerQuota Quota, BlobContainerRetention Retention);

/// <summary>A version of a blob, as a listing of versions names it.</summary>
/// <param name="Name">The blob's name.</param>
/// <param name="VersionTag">The version's tag, which reads, restores and deletes it.</param>
/// <param name="Size">The version's length in bytes; zero for a delete marker.</param>
/// <param name="ContentType">The content type its upload gave; null for none, and for a delete marker.</param>
/// <param name="LastModified">When the version was uploaded, or for a delete marker, when the blob was deleted.</param>
/// <param name="IsCurrent">Whether it is the blob's current version.</param>
/// <param name="IsDeleteMarker">Whether it is a delete marker, which stands for a delete and holds no bytes.</param>
public sealed record BlobVersionItem(string Name, string VersionTag, long Size, string ContentType, DateTimeOffset LastModified,
    bool IsCurrent, bool IsDeleteMarker);
