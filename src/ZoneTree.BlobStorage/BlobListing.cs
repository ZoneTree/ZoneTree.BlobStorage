namespace ZoneTree.BlobStorage;

/// <summary>What a listing reads.</summary>
public sealed class BlobListOptions
{
  /// <summary>The most entries a page holds, blobs and prefixes together.</summary>
  public const int MaximumPageSize = 5000;

  /// <summary>The prefix the names start with; null for every name.</summary>
  public string Prefix { get; init; }

  /// <summary>
  /// The delimiter that groups names: a name with it after the prefix is listed as the prefix up to
  /// and with the delimiter; null for no grouping.
  /// </summary>
  public string Delimiter { get; init; }

  /// <summary>The most entries a page holds, from 1 to <see cref="MaximumPageSize"/>.</summary>
  public int PageSize { get; init; } = 1000;

  /// <summary>The token of the page to read, from the page before it; null for the first page.</summary>
  public string ContinuationToken { get; init; }
}

/// <summary>A page of a listing.</summary>
/// <param name="Blobs">The blobs of the page, in name order.</param>
/// <param name="Prefixes">The prefixes up to a delimiter that the page reached, in name order.</param>
/// <param name="ContinuationToken">The token of the next page; null after the last page.</param>
public sealed record BlobListing(IReadOnlyList<BlobItem> Blobs, IReadOnlyList<string> Prefixes, string ContinuationToken);

/// <summary>A blob as a listing names it.</summary>
public sealed record BlobItem(string Name, long Size, string VersionTag, string ContentType, DateTimeOffset LastModified);
