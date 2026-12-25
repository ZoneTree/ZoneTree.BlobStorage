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
/// from their payload with <see cref="FormatReader"/>, so the codec does not deserialize.
/// </summary>
internal sealed class WireCodec : ISocketMessageCodec
{
  internal static readonly WireCodec Shared = new();

  public void Serialize<T>(T value, IBufferWriter<byte> output)
  {
    if (value is not IWireMessage)
      throw new NotSupportedException($"{typeof(T)} is not a blob message.");
    ((IWireMessage)value).Write(new FormatWriter(output));
  }

  public T Deserialize<T>(ReadOnlySequence<byte> payload)
      => throw new NotSupportedException("Blob messages are read from their payload.");
}

internal readonly struct WireMessage<TState>(TState state, Action<FormatWriter, TState> write) : IWireMessage
{
  public void Write(FormatWriter writer) => write(writer, state);
}
