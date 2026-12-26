using System.Buffers;
using PureGate.Socket.Protocol;

namespace ZoneTree.BlobStorage.Protocol;

/// <summary>
/// Bounds one outgoing message. Requests write directly into the transport writer.
/// A reply owns its pooled bytes until PureGate finishes the send, even on failure.
/// </summary>
internal sealed class WireOutput : IBufferWriter<byte>, IMemoryOwner<byte>
{
  [ThreadStatic] static WireOutput cached;
  Action sent;

  IBufferWriter<byte> destination;
  byte[] buffer = [];
  int written;

  WireOutput() { }

  /// <summary>An output that keeps what is written in a pooled buffer until it is disposed.</summary>
  internal static WireOutput Take()
  {
    var output = cached ?? new WireOutput();
    cached = null;
    return output;
  }

  internal static void WriteRequest(IWireMessage message, IBufferWriter<byte> destination)
  {
    using var output = Take();
    output.destination = destination;
    message.Write(new FormatWriter(output));
  }

  internal static SocketResponse Reply<T>(SocketRequest request, WireFields<T> fields, T value, Action onSent = null)
  {
    var output = Take();
    try
    {
      fields.Write(new FormatWriter(output), value);
      var reply = request.SuccessOwned(output, output.written);
      output.sent = onSent;
      return reply;
    }
    catch
    {
      output.Dispose();
      throw;
    }
  }

  internal Memory<byte> Written => buffer.AsMemory(0, written);

  Memory<byte> IMemoryOwner<byte>.Memory => Written;

  /// <summary>Drops what was written past a length.</summary>
  internal void Truncate(int length) => written = length;

  public Memory<byte> GetMemory(int sizeHint = 0)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
    // FormatWriter reserves up to ten bytes for a varint even when it writes one.
    // Allow headroom for such hints, then check the exact length on Advance.
    if (sizeHint > WireBlobs.MaxMessageBytes - written)
      throw TooLarge();
    if (destination != null)
      return destination.GetMemory(sizeHint);

    var needed = written + Math.Max(1, sizeHint);
    if (needed > buffer.Length)
    {
      var next = ArrayPool<byte>.Shared.Rent(Math.Max(512, needed));
      buffer.AsSpan(0, written).CopyTo(next);
      if (buffer.Length != 0)
        ArrayPool<byte>.Shared.Return(buffer);
      buffer = next;
    }
    return buffer.AsMemory(written);
  }

  public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

  public void Advance(int count)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(count);
    if (count > WireBlobs.MaxPayloadBytes - written)
      throw TooLarge();
    if (destination != null)
      destination.Advance(count);
    else
      ArgumentOutOfRangeException.ThrowIfGreaterThan(count, buffer.Length - written);
    written += count;
  }

  static ArgumentOutOfRangeException TooLarge() =>
      new("payload", $"A blob request or reply can carry at most {WireBlobs.MaxPayloadBytes} bytes.");

  public void Dispose()
  {
    if (buffer.Length != 0)
      ArrayPool<byte>.Shared.Return(buffer);
    buffer = [];
    destination = null;
    written = 0;
    var notify = sent;
    sent = null;
    cached = this;
    notify?.Invoke();
  }
}
