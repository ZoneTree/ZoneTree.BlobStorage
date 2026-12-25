using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>Reads of the streams a client writes blobs from.</summary>
internal static class BlobStreams
{
  /// <summary>Reads a stream into a buffer until it is full or the stream ends, and returns how much it read.</summary>
  internal static async Task<int> FillAsync(Stream content, Memory<byte> buffer, CancellationToken cancellationToken)
  {
    var filled = 0;
    while (filled < buffer.Length)
    {
      var read = await content.ReadAsync(buffer[filled..], cancellationToken).ConfigureAwait(false);
      if (read == 0)
        break;
      filled += read;
    }
    return filled;
  }

  /// <summary>Reads a stream into a buffer until it holds a piece, as large as a request carries, or the stream ends.</summary>
  internal static Task<int> FillPieceAsync(Stream content, byte[] buffer, CancellationToken cancellationToken)
      => FillAsync(content, buffer.AsMemory(0, WireBlobs.MaximumPieceBytes), cancellationToken);
}
