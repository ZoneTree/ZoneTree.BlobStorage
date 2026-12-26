using ZoneTree.Exceptions;

namespace ZoneTree.BlobStorage;

/// <summary>No container has the name, or the container was deleted.</summary>
public sealed class BlobContainerNotFoundException(string message = null) : ZoneTreeException(message);

/// <summary>A container has the name already.</summary>
public sealed class BlobContainerAlreadyExistsException(string message = null) : ZoneTreeException(message);

/// <summary>No blob has the name in the container.</summary>
public sealed class BlobNotFoundException(string message = null) : ZoneTreeException(message);

/// <summary>The conditions of a request do not hold for the blob as it is.</summary>
public sealed class BlobConditionFailedException(string message = null) : ZoneTreeException(message);

/// <summary>Stored bytes of a blob fail their checksums, or an upload's bytes fail the checksum it gave.</summary>
public sealed class BlobCorruptionException(string message = null) : ZoneTreeException(message);

/// <summary>No upload in parts has the id: it never began, completed, or was aborted.</summary>
public sealed class BlobUploadNotFoundException(string message = null) : ZoneTreeException(message);

/// <summary>A write would take a container past a bound of its quota; it changed no blob.</summary>
public sealed class BlobQuotaExceededException(string message = null) : ZoneTreeException(message);

/// <summary>A batch upload ended, and some of its blobs were refused and not stored. The others were stored.</summary>
public sealed class BlobUploadManyException : ZoneTreeException
{
  /// <summary>Creates the exception from what became of each blob, of which at least one has an error.</summary>
  public BlobUploadManyException(IReadOnlyList<BlobUploadResult> results) : base(Describe(results)) => Results = results;

  /// <summary>What became of each blob, in the order they were given.</summary>
  public IReadOnlyList<BlobUploadResult> Results { get; }

  static string Describe(IReadOnlyList<BlobUploadResult> results)
  {
    ArgumentNullException.ThrowIfNull(results);
    var failed = results.Where(result => result.Error != null).ToArray();
    return failed.Length == 0 ? "A batch upload failed."
        : $"{failed.Length} of {results.Count} blobs were not uploaded. The first is '{failed[0].Name}': {failed[0].Error.Message}";
  }
}

/// <summary>A batch delete ended, and some of its deletes were refused, so those blobs stay. The others were deleted.</summary>
public sealed class BlobDeleteManyException : ZoneTreeException
{
  /// <summary>Creates the exception from what became of each blob, of which at least one has an error.</summary>
  public BlobDeleteManyException(IReadOnlyList<BlobDeletionResult> results) : base(Describe(results)) => Results = results;

  /// <summary>What became of each blob, in the order they were given.</summary>
  public IReadOnlyList<BlobDeletionResult> Results { get; }

  static string Describe(IReadOnlyList<BlobDeletionResult> results)
  {
    ArgumentNullException.ThrowIfNull(results);
    var failed = results.Where(result => result.Error != null).ToArray();
    return failed.Length == 0 ? "A batch delete failed."
        : $"{failed.Length} of {results.Count} blobs were not deleted. The first is '{failed[0].Name}': {failed[0].Error.Message}";
  }
}

/// <summary>
/// An encrypted container cannot open a blob or read a name: it is not encrypted, needs a key that was not given, or was
/// not written for this place.
/// </summary>
public sealed class BlobDecryptionException(string message = null) : ZoneTreeException(message);
