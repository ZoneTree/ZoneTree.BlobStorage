using System.Collections.Concurrent;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// An upload in parts that encrypts each part on its own. Its completion seals a digest of the parts, which shows a reader
/// whether one is missing.
/// </summary>
internal sealed class EncryptedBlobUpload(EncryptedBlobContainer container, RemoteBlobUpload upload, string name, BlobSeal seal) : IBlobUpload
{
  // The parts that went through here, which the server must have at completion.
  readonly ConcurrentDictionary<int, bool> sent = new();

  public string Id => upload.Id;

  public string Name => name;

  public async Task<BlobPart> UploadPartAsync(int number, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
  {
    var size = EncryptedLayout.StoredSize(content.Length);
    if (size > WireBlobs.MaximumPieceBytes)
    {
      using var stream = new EncryptingStream(content, seal.ContentKey, number);
      return Sent(await upload.UploadPartAsync(number, stream, cancellationToken).ConfigureAwait(false));
    }
    using var buffer = new RentedBuffer((int)size);
    var length = PieceEncryptor.EncryptAll(seal.ContentKey, number, content.Span, buffer.Array);
    return Sent(await upload.UploadPartAsync(number, buffer.Array.AsMemory(0, length), cancellationToken).ConfigureAwait(false));
  }

  public async Task<BlobPart> UploadPartAsync(int number, Stream content, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(content);
    using var stream = new EncryptingStream(content, seal.ContentKey, number);
    return Sent(await upload.UploadPartAsync(number, stream, cancellationToken).ConfigureAwait(false));
  }

  BlobPart Sent(BlobPart part)
  {
    sent[part.Number] = true;
    return Reveal(part);
  }

  static BlobPart Reveal(BlobPart part) => part with { Size = EncryptedLayout.PlainSize(part.Size) };

  public async Task<IReadOnlyList<BlobPart>> GetPartsAsync(CancellationToken cancellationToken = default)
      => [.. (await upload.GetPartsAsync(cancellationToken).ConfigureAwait(false)).Select(Reveal)];

  public async Task<BlobProperties> CompleteAsync(IReadOnlyList<int> parts = null, CancellationToken cancellationToken = default)
  {
    RemoteBlobUpload.Validate(parts);
    var stored = (await upload.GetPartsAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(static part => part.Number, static part => part.Size);
    if (parts == null)
    {
      if (sent.Keys.FirstOrDefault(number => !stored.ContainsKey(number)) is > 0 and var lost)
        throw new BlobCorruptionException($"The server has lost part {lost} of upload '{Id}'.");
      if (stored.Count == 0)
        throw new ArgumentException($"Upload '{Id}' holds no part to complete with.", nameof(parts));
      parts = [.. stored.Keys.Order()];
    }
    foreach (var number in parts)
    {
      if (!stored.ContainsKey(number))
        throw new ArgumentException($"Upload '{Id}' holds no part {number}.", nameof(parts));
    }
    var layout = EncryptedLayout.OfParts(parts.Select(number => (number, stored[number])));
    var complete = seal with { PartsDigest = layout.Digest(), PartsSize = layout.Size };
    var (properties, _) = await upload.CompleteCoreAsync(parts, container.Close(complete, name), cancellationToken).ConfigureAwait(false);
    return container.Reveal(properties, name, complete);
  }

  public Task AbortAsync(CancellationToken cancellationToken = default) => upload.AbortAsync(cancellationToken);
}
