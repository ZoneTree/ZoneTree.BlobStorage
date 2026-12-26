using System.Buffers;
using PureGate.Socket.Serialization;

namespace ZoneTree.BlobStorage.Protocol;

/// <summary>A blob message that writes its own fields.</summary>
internal interface IWireMessage
{
  void Write(FormatWriter writer);
}

/// <summary>
/// Writes blob messages straight into the transport's pooled buffers. Messages are read
/// from their payload with <see cref="FormatReader"/>, so the codec only hands over a reply's bytes.
/// </summary>
internal sealed class WireCodec : ISocketMessageCodec
{
  internal static readonly WireCodec Shared = new();

  public void Serialize<T>(T value, IBufferWriter<byte> output)
  {
    if (value is not IWireMessage message)
      throw new NotSupportedException($"{typeof(T)} is not a blob message.");
    WireOutput.WriteRequest(message, output);
  }

  // The transport reuses its reply buffer after this returns, so a pooled reply is copied into a buffer the caller owns.
  public T Deserialize<T>(ReadOnlySequence<byte> payload)
  {
    if (typeof(T) != typeof(SharedBuffer))
      throw new NotSupportedException("Blob messages are read from their payload.");
    var reply = new SharedBuffer((int)payload.Length);
    payload.CopyTo(reply.Memory.Span);
    return (T)(object)reply;
  }
}

/// <remarks>A class, as the codec takes it as an <see cref="IWireMessage"/>, and each call it goes through would copy a struct.</remarks>
internal sealed class WireMessage<TState>(TState state, Action<FormatWriter, TState> write) : IWireMessage
{
  public void Write(FormatWriter writer) => write(writer, state);
}
