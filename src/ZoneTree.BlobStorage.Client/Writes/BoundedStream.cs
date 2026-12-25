namespace ZoneTree.BlobStorage.Client;

/// <summary>A stream of at most a length of another, after a byte read ahead of it, for a part read from a stream as it goes out.</summary>
internal sealed class BoundedStream(Stream source, long limit) : Stream
{
  long remaining = limit;
  int ahead = -1;

  /// <summary>Whether the source ended before the limit.</summary>
  internal bool SourceEnded { get; private set; }

  /// <summary>Gives a byte read from the source ahead of the stream first.</summary>
  internal void Prepend(byte value) => ahead = value;

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();
  public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
  public override void Flush() { }
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

  public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

  public override int Read(Span<byte> buffer)
  {
    var prefix = Prepare(buffer, out var length);
    return length == 0 ? prefix : prefix + Consume(source.Read(buffer.Slice(prefix, length)));
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    var prefix = Prepare(buffer.Span, out var length);
    if (length == 0)
      return prefix;
    var read = await source.ReadAsync(buffer.Slice(prefix, length), cancellationToken).ConfigureAwait(false);
    return prefix + Consume(read);
  }

  int Prepare(Span<byte> buffer, out int length)
  {
    var prefix = 0;
    if (remaining > 0 && !buffer.IsEmpty && ahead >= 0)
    {
      buffer[0] = (byte)ahead;
      ahead = -1;
      --remaining;
      prefix = 1;
    }
    length = (int)Math.Min(buffer.Length - prefix, remaining);
    return prefix;
  }

  int Consume(int read)
  {
    if (read == 0)
      SourceEnded = true;
    remaining -= read;
    return read;
  }
}
