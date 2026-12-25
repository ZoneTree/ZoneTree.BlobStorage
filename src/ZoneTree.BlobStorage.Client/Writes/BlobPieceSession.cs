using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BlobPieceSession
{
  const int PieceBytes = WireBlobs.MaximumPieceBytes;

  // The connection the write began on, which holds it.
  readonly ZoneTreeBlobClient Route;
  readonly long Id;
  // The write, as its pieces and its end name it first.
  readonly WireMessage<long> Target;
  readonly XxHash3 Checksum = new();

  BlobPieceSession(ZoneTreeBlobClient route, long id)
  {
    Route = route;
    Id = id;
    Target = WireTarget.Id(id);
  }

  /// <summary>The bytes sent so far.</summary>
  internal long Length { get; private set; }

  /// <summary>
  /// Writes in pieces through a route: begins the write with a call whose reply is its id on the connection it ran on,
  /// sends its bytes there, and commits it, returning the commit's reply; a write that fails is ended.
  /// </summary>
  internal static async Task<TReply> WriteAsync<TBeginTarget, TBegin, TReply>(ZoneTreeBlobClient route, WireCall<TBegin, long> begin, TBeginTarget beginTarget,
      TBegin fields, WireCall<(long Length, string Checksum), TReply> commit, Func<BlobPieceSession, Task> send, CancellationToken cancellationToken)
      where TBeginTarget : IWireMessage
  {
    var id = await route.CallAsync(begin, beginTarget, fields, cancellationToken).ConfigureAwait(false);
    var session = new BlobPieceSession(route, id);
    try
    {
      await send(session).ConfigureAwait(false);
      var written = (session.Length, WireBlobs.ChecksumText(session.Checksum.GetCurrentHashAsUInt64()));
      return await session.Route.CallAsync(commit, session.Target, written, cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      await session.AbortAsync().ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>Sends bytes as the write's next pieces, each as large as a request carries.</summary>
  internal async Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
  {
    for (var offset = 0; offset < bytes.Length; offset += PieceBytes)
      await SendPieceAsync(bytes.Slice(offset, Math.Min(PieceBytes, bytes.Length - offset)), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Sends the bytes of a stream as the write's next pieces, from a first piece already read into one buffer: each
  /// piece goes out while the next one is read into the other, until the stream ends.
  /// </summary>
  /// <exception cref="ArgumentOutOfRangeException">The write would hold more than the most bytes given.</exception>
  internal async Task SendAsync(Stream content, byte[] current, int length, byte[] next, long maximum, CancellationToken cancellationToken)
  {
    while (length > 0)
    {
      if (Length + length > maximum)
        throw new ArgumentOutOfRangeException(nameof(content), Length + length, $"A part or an append has at most {maximum} bytes.");
      var sending = SendPieceAsync(current.AsMemory(0, length), cancellationToken);
      var reading = BlobStreams.FillPieceAsync(content, next, cancellationToken);
      try
      {
        await sending.ConfigureAwait(false);
      }
      finally
      {
        length = await reading.ConfigureAwait(false);
      }
      (current, next) = (next, current);
    }
  }

  async Task SendPieceAsync(ReadOnlyMemory<byte> piece, CancellationToken cancellationToken)
  {
    await Route.CallAsync(WireBlobCalls.AppendPiece, Target, (Length, piece), cancellationToken).ConfigureAwait(false);
    Checksum.Append(piece.Span);
    Length += piece.Length;
  }

  async Task AbortAsync()
  {
    try
    {
      await Route.CallAsync(WireBlobCalls.AbortPieces, WireTarget.None, Id, CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
    }
  }
}
