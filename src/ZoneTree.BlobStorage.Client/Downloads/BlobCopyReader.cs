using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BlobCopyReader(ZoneTreeBlobClient client, long container, string name, BlobLayout layout)
{
  internal async Task<byte[]> ReadAsync(BlobSegment segment, CancellationToken cancellationToken)
  {
    try
    {
      await using var stream = await client.Peer.OpenStreamAsync(WireBlobs.Service, WireBlobs.ReadExtent,
          new BlobExtentReadRequest(container, layout.ExtentKey, layout.WriteId, segment.Index, segment.Extent, segment.From, segment.Count),
          cancellationToken).ConfigureAwait(false);
      var buffer = new byte[segment.Count];
      await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
      return buffer;
    }
    catch (SocketProtocolException error)
    {
      throw WireErrors.From(error.ErrorCode, error.Message);
    }
    catch (EndOfStreamException error)
    {
      throw new BlobCorruptionException($"The read of an extent of blob '{name}' ended before its bytes did: {error.Message}");
    }
  }
}
