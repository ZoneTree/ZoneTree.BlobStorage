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

  public override int Read(byte[] buffer, int offset, int count)
      => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    if (remaining == 0 || buffer.IsEmpty)
      return 0;
    var written = 0;
    if (ahead >= 0)
    {
      buffer.Span[0] = (byte)ahead;
      ahead = -1;
      --remaining;
      written = 1;
      buffer = buffer[1..];
      if (remaining == 0 || buffer.IsEmpty)
        return written;
    }
    var read = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken).ConfigureAwait(false);
    if (read == 0)
      SourceEnded = true;
    remaining -= read;
    return written + read;
  }
}
