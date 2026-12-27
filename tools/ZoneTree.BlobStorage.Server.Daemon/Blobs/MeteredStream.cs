namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Counts the bytes that go through a stream, which it does not close.</summary>
internal sealed class MeteredStream(Stream inner, Action<int> count) : Stream
{
  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    count(read);
    return read;
  }

  public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
  {
    await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    count(buffer.Length);
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
  public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override bool CanRead => inner.CanRead;
  public override bool CanSeek => false;
  public override bool CanWrite => inner.CanWrite;
  public override long Length => throw new NotSupportedException();
  public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
  public override void Flush() => inner.Flush();
  public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
  public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
}
