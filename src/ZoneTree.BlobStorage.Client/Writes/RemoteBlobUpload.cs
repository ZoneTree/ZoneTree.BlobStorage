using System.IO.Hashing;
using System.Runtime.ExceptionServices;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class RemoteBlobUpload(RemoteBlobContainer container, BlobUploadInfo info) : IBlobUpload
{
  const int PieceBytes = WireBlobs.MaximumPieceBytes;

  public string Id { get; } = info.Id;

  public string Name { get; } = info.Name;

  /// <summary>The metadata the upload began with.</summary>
  internal IReadOnlyDictionary<string, string> Metadata { get; } = info.Metadata;

  static void Validate(int number)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(number, 1, nameof(number));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(number, BlobLimits.MaximumParts, nameof(number));
  }

  public async Task<BlobPart> UploadPartAsync(int number, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
  {
    Validate(number);
    var client = container.Storage;
    if (content.Length > PieceBytes)
      return await WritePartAsync(client, number, part => part.SendAsync(content, cancellationToken), cancellationToken).ConfigureAwait(false);
    var checksum = WireBlobs.ChecksumText(XxHash3.HashToUInt64(content.Span));
    return await client.CallAsync(WireBlobCalls.PutPart, container.Target, (Id, info.Target, number, checksum, content), cancellationToken)
        .ConfigureAwait(false);
  }

  public async Task<BlobPart> UploadPartAsync(int number, Stream content, CancellationToken cancellationToken = default)
  {
    Validate(number);
    ArgumentNullException.ThrowIfNull(content);
    using var current = new RentedBuffer(PieceBytes);
    using var next = new RentedBuffer(PieceBytes);
    var length = await BlobStreams.FillPieceAsync(content, current.Array, cancellationToken).ConfigureAwait(false);
    if (length < PieceBytes)
      return await UploadPartAsync(number, current.Array.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
    return await WritePartAsync(container.Storage, number, part =>
        part.SendAsync(content, current.Array, length, next.Array, BlobLimits.MaximumPartSize, cancellationToken), cancellationToken)
        .ConfigureAwait(false);
  }

  Task<BlobPart> WritePartAsync(ZoneTreeBlobClient client, int number, Func<BlobPieceSession, Task> send, CancellationToken cancellationToken)
      => BlobPieceSession.WriteAsync(client, WireBlobCalls.BeginPart, container.Target, (Id, info.Target, number), WireBlobCalls.CommitPart, send,
          cancellationToken);

  public Task<IReadOnlyList<BlobPart>> GetPartsAsync(CancellationToken cancellationToken = default)
      => container.CallAsync(WireBlobCalls.UploadParts, Id, cancellationToken);

  public async Task<BlobProperties> CompleteAsync(IReadOnlyList<int> parts = null, CancellationToken cancellationToken = default)
      => (await CompleteCoreAsync(parts, metadata: null, cancellationToken).ConfigureAwait(false)).Properties;

  /// <summary>Checks the numbers of the parts that a blob is made of; null stands for every part.</summary>
  internal static void Validate(IReadOnlyList<int> parts)
  {
    if (parts == null)
      return;
    if (parts.Count == 0 || parts.Count > BlobLimits.MaximumParts)
      throw new ArgumentException($"A blob is made of 1 to {BlobLimits.MaximumParts} parts.", nameof(parts));
    for (var index = 1; index < parts.Count; ++index)
    {
      if (parts[index] <= parts[index - 1])
        throw new ArgumentException("The parts of a blob are named in ascending order, each once.", nameof(parts));
    }
  }

  /// <summary>
  /// Completes the upload, and returns its blob's properties with when a staged blob expires, or zero. Metadata that are
  /// not null replace those the upload began with.
  /// </summary>
  internal async Task<(BlobProperties Properties, long ExpiresTicks)> CompleteCoreAsync(IReadOnlyList<int> parts,
      IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
  {
    Validate(parts);
    return await container.CallAsync(WireBlobCalls.CompleteUpload, (Id, parts, metadata), cancellationToken).ConfigureAwait(false);
  }

  public async Task AbortAsync(CancellationToken cancellationToken = default)
      => await container.CallAsync(WireBlobCalls.AbortUpload, Id, cancellationToken).ConfigureAwait(false);
}
