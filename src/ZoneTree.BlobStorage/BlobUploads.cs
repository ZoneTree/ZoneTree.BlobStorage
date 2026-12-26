namespace ZoneTree.BlobStorage;

/// <summary>
/// An upload of a blob in parts: parts can be uploaded concurrently in any order, and
/// an upload can be resumed by its id from any client. The
/// blob is created once the upload completes, from its parts in the order of their numbers; until then the
/// blob stays as it was.
/// </summary>
public interface IBlobUpload
{
  /// <summary>The upload's id, which resumes it.</summary>
  string Id { get; }

  /// <summary>The name of the blob the upload creates.</summary>
  string Name { get; }

  /// <summary>Uploads a part from a stream, read to its end; an upload of a part that was uploaded before replaces it.</summary>
  /// <param name="number">The part's number, from 1 to <see cref="BlobLimits.MaximumParts"/>.</param>
  /// <param name="content">The contents of the part.</param>
  /// <param name="cancellationToken">Cancels the upload of this part.</param>
  /// <exception cref="ArgumentOutOfRangeException">The number is out of range, or the part is larger than <see cref="BlobLimits.MaximumPartSize"/>.</exception>
  /// <exception cref="BlobUploadNotFoundException">The upload completed, or was aborted.</exception>
  Task<BlobPart> UploadPartAsync(int number, Stream content, CancellationToken cancellationToken = default);

  /// <summary>Uploads a part from bytes; an upload of a part that was uploaded before replaces it.</summary>
  /// <param name="number">The part's number, from 1 to <see cref="BlobLimits.MaximumParts"/>.</param>
  /// <param name="content">The contents of the part.</param>
  /// <param name="cancellationToken">Cancels the upload of this part.</param>
  /// <exception cref="ArgumentOutOfRangeException">The number is out of range, or the part is larger than <see cref="BlobLimits.MaximumPartSize"/>.</exception>
  /// <exception cref="BlobUploadNotFoundException">The upload completed, or was aborted.</exception>
  Task<BlobPart> UploadPartAsync(int number, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);

  /// <summary>Reads the parts uploaded so far, in the order of their numbers.</summary>
  /// <exception cref="BlobUploadNotFoundException">The upload completed, or was aborted.</exception>
  Task<IReadOnlyList<BlobPart>> GetPartsAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Completes the upload: the blob is created, or replaced at once, from the parts named, in the order of their
  /// numbers, and returns its properties. Parts uploaded but not named are discarded.
  /// </summary>
  /// <param name="parts">The numbers of the parts the blob is made of, in ascending order; null for every part uploaded.</param>
  /// <param name="cancellationToken">Cancels the completion request.</param>
  /// <exception cref="ArgumentException">The numbers are not ascending, or name a part that was not uploaded.</exception>
  /// <exception cref="BlobConditionFailedException">The upload's conditions do not hold.</exception>
  /// <exception cref="BlobUploadNotFoundException">The upload completed, or was aborted.</exception>
  Task<BlobProperties> CompleteAsync(IReadOnlyList<int> parts = null, CancellationToken cancellationToken = default);

  /// <summary>Aborts the upload and discards its parts; nothing happens if it completed or was aborted.</summary>
  Task AbortAsync(CancellationToken cancellationToken = default);
}

/// <summary>A part of an upload.</summary>
/// <param name="Number">The part's number.</param>
/// <param name="Size">Its length in bytes.</param>
/// <param name="Checksum">The checksum of its bytes, as 16 hexadecimal digits.</param>
public sealed record BlobPart(int Number, long Size, string Checksum);

/// <summary>An upload in parts that has neither completed nor been aborted.</summary>
/// <param name="Id">The upload's id.</param>
/// <param name="Name">The name of the blob it creates; null for an upload that stages a blob, which has none, or whose record is damaged, which can only be aborted.</param>
/// <param name="StartedAt">When it began.</param>
public sealed record BlobUploadItem(string Id, string Name, DateTimeOffset StartedAt);

/// <summary>The limits of blobs and their uploads.</summary>
public static class BlobLimits
{
  /// <summary>The most parts an upload has.</summary>
  public const int MaximumParts = 10_000;

  /// <summary>The largest part of an upload, and the largest append.</summary>
  public const long MaximumPartSize = 5L * 1024 * 1024 * 1024;

  /// <summary>The most appends an append blob holds.</summary>
  public const int MaximumAppends = 50_000;
}
