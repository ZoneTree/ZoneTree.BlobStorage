using System.Collections.Concurrent;
using PureGate.Socket.Handling;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>One-shot bodies pulled by the server over the same authenticated connection.</summary>
internal sealed class UploadStreams : ISocketPeerHandler
{
  readonly ConcurrentDictionary<Guid, Body> pending = new();

  internal async ValueTask<SocketRequestResult> SendAsync(SocketPeer peer, string operation, IWireMessage header,
      ReadOnlyMemory<byte> content, CancellationToken token)
  {
    var id = Guid.NewGuid();
    using var body = new Body(content);
    if (!pending.TryAdd(id, body))
      throw new InvalidOperationException("Duplicate upload identifier.");
    try
    {
      var message = new WireMessage<(Guid Id, int Length, IWireMessage Header)>((id, content.Length, header), static (writer, fields) =>
      {
        writer.WriteGuid(fields.Id);
        writer.WriteVarUInt((ulong)fields.Length);
        fields.Header.Write(writer);
      });
      return await peer.RequestAsync(WireBlobs.UploadService, operation, message, token).ConfigureAwait(false);
    }
    finally { pending.TryRemove(id, out _); }
  }

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken token)
  {
    if (request.Service != WireBlobs.UploadService || request.Operation != WireBlobs.ReadUploadBody)
      return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.UnsupportedOperation, "Unknown stream."));
    var reader = new FormatReader(request.Payload);
    var id = reader.ReadGuid();
    reader.EnsureEnd();
    return ValueTask.FromResult(pending.TryRemove(id, out var body)
        ? SocketStreamResponse.Success(body)
        : SocketStreamResponse.Failed(SocketProtocolError.Cancelled, "Upload no longer available."));
  }

  public ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken token)
      => ValueTask.FromResult(SocketResponse.Failed(SocketProtocolError.UnsupportedOperation, "Unknown request."));

  // On cancellation the caller may immediately reuse its memory. Dispose waits
  // only for a copy already in progress on this particular body.
  sealed class Body(ReadOnlyMemory<byte> content) : Stream
  {
    readonly Lock gate = new();

    public override int Read(Span<byte> buffer)
    {
      lock (gate)
      {
        var count = Math.Min(buffer.Length, content.Length);
        content.Span[..count].CopyTo(buffer);
        content = content[count..];
        return count;
      }
    }

    protected override void Dispose(bool disposing)
    {
      lock (gate)
        content = default;
      base.Dispose(disposing);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => cancellationToken.IsCancellationRequested ? ValueTask.FromCanceled<int>(cancellationToken) : ValueTask.FromResult(Read(buffer.Span));
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }
}
