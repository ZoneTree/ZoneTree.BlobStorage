using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BlobCopyReader(ZoneTreeBlobClient client, long container, string name, BlobLayout layout)
{
  internal async Task<RentedBuffer> ReadAsync(BlobSegment segment, CancellationToken cancellationToken)
  {
    var buffer = new RentedBuffer(segment.Count);
    try
    {
      await using var stream = await client.Peer.OpenStreamAsync(WireBlobs.Service, WireBlobs.ReadExtent,
          new BlobExtentReadRequest(container, layout.ExtentKey, layout.WriteId, segment.Index, segment.Extent, segment.From, segment.Count),
          cancellationToken).ConfigureAwait(false);
      await stream.ReadExactlyAsync(buffer.Array.AsMemory(0, segment.Count), cancellationToken).ConfigureAwait(false);
      return buffer;
    }
    catch (Exception error)
    {
      buffer.Dispose();
      if (error is SocketProtocolException protocol)
        throw WireErrors.From(protocol.ErrorCode, protocol.Message);
      if (error is EndOfStreamException)
        throw new BlobCorruptionException($"The read of an extent of blob '{name}' ended before its bytes did: {error.Message}");
      throw;
    }
  }
}
