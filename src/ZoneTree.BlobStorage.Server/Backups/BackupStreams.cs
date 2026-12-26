using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using PureGate.Socket.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>A stream that is only read, forwards and asynchronously.</summary>
internal abstract class ReadOnlyStream : Stream
{
  public abstract override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();
  public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
  public override void Flush() { }
  public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A stream that changes how another is read, and owns it.</summary>
internal abstract class StreamWrapper(Stream content) : ReadOnlyStream
{
  protected Stream Content => content;

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      content.Dispose();
    base.Dispose(disposing);
  }

  public override async ValueTask DisposeAsync()
  {
    await content.DisposeAsync().ConfigureAwait(false);
    await base.DisposeAsync().ConfigureAwait(false);
  }
}

/// <summary>
/// The records of a snapshot for a client: for each step a byte for its kind, then the hash of a chunk, and for one the
/// client lacks its length and content. A container ends with its ID and the bytes of its rows. Numbers are little-endian.
/// </summary>
internal sealed class RecordStream(IEnumerable<RecordStep> steps) : ReadOnlyStream
{
  readonly IEnumerator<RecordStep> steps = steps.GetEnumerator();
  readonly ArrayBufferWriter<byte> output = new();
  int at;

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    if (at == output.WrittenCount)
    {
      output.ResetWrittenCount();
      at = 0;
      // Reading and encoding a chunk takes a while, and the caller has a connection to serve.
      if (!await Task.Run(steps.MoveNext, cancellationToken).ConfigureAwait(false))
        return 0;
      Write(steps.Current);
    }
    var count = Math.Min(buffer.Length, output.WrittenCount - at);
    output.WrittenSpan.Slice(at, count).CopyTo(buffer.Span);
    at += count;
    return count;
  }

  void Write(RecordStep step)
  {
    if (step.Hash == null)
    {
      output.Write([WireBackups.ContainerEnd]);
      WriteLong(step.Container);
      WriteLong(step.Bytes);
      return;
    }
    output.Write([step.Rows == null ? WireBackups.StoredChunk : WireBackups.SentChunk]);
    output.Write(step.Hash);
    if (step.Rows == null)
      return;
    var content = RecordChunks.Encode(step.Rows);
    WriteLong(content.Length);
    output.Write(content);
  }

  void WriteLong(long value)
  {
    BinaryPrimitives.WriteInt64LittleEndian(output.GetSpan(sizeof(long)), value);
    output.Advance(sizeof(long));
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      steps.Dispose();
    base.Dispose(disposing);
  }
}

/// <summary>A stream that the server sends to a client, which gets its errors as those of a request.</summary>
internal sealed class ServedStream(Stream content, BlobActivity activity, StreamCount count) : StreamWrapper(content)
{
  bool complete;
  string failure;
  int disposed;

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    try
    {
      var read = await Content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
      complete |= read == 0;
      return read;
    }
    catch (Exception error) when (error is not OperationCanceledException)
    {
      throw new SocketProtocolException(failure = WireErrors.CodeOf(error), error.Message);
    }
  }

  protected override void Dispose(bool disposing)
  {
    base.Dispose(disposing);
    if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
    {
      count.End(failure, complete);
      activity.End();
    }
  }
}

/// <summary>A piece of a volume from another server, which fails instead of ending unless its checksum is right.</summary>
internal sealed class CheckedPiece(Stream content, string name, VolumePiece piece) : StreamWrapper(content)
{
  readonly XxHash3 hash = VolumePieces.HashOf(name);
  readonly byte[] trailer = new byte[VolumePieces.TrailerLength];
  long position;

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    if (buffer.Length == 0)
      return 0;
    var left = piece.Length + trailer.Length - position;
    // One byte more shows a piece that goes on.
    var read = await Content.ReadAsync(left == 0 ? new byte[1] : buffer[..(int)Math.Min(buffer.Length, left)], cancellationToken).ConfigureAwait(false);
    if (left == 0)
      return read == 0 && BinaryPrimitives.ReadUInt64LittleEndian(trailer) == hash.GetCurrentHashAsUInt64() ? 0
          : throw new IOException($"'{name}' was damaged on its way from the server.");
    if (read == 0)
      throw new IOException($"The server ended '{name}' early.");
    var bytes = buffer.Span[..read];
    var body = (int)Math.Clamp(piece.Length - position, 0, read);
    hash.Append(bytes[..body]);
    bytes[body..].CopyTo(trailer.AsSpan((int)Math.Max(position - piece.Length, 0)));
    position += read;
    return read;
  }
}
