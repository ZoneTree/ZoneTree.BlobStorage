using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// The content of a download whose bytes came with its reply. The first read checks them all, so a reader
/// gets no byte of damaged content. Disposing the stream gives up its share of the reply's buffer.
/// </summary>
/// <param name="name">The blob's name, as errors give it.</param>
/// <param name="content">The bytes of the range the download reads.</param>
/// <param name="checksum">The checksum of the bytes, or null for a range, which has none.</param>
/// <param name="buffer">The share of the buffer that holds the bytes.</param>
internal sealed class BlobBytesStream(string name, ReadOnlyMemory<byte> content, string checksum, SharedBuffer buffer) : Stream
{
  const int Reading = 1, Disposed = 2;
  int position;
  int state;
  bool verified;

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => content.Length;
  public override long Position { get => position; set => throw new NotSupportedException(); }
  public override void Flush() { }
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

  public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

  public override int Read(Span<byte> destination)
  {
    BeginRead();
    try
    {
      var rest = Rest();
      var count = Math.Min(rest.Length, destination.Length);
      rest.Span[..count].CopyTo(destination);
      position += count;
      return count;
    }
    finally { EndRead(); }
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
  {
    if (cancellationToken.IsCancellationRequested)
      return ValueTask.FromCanceled<int>(cancellationToken);
    try { return ValueTask.FromResult(Read(destination.Span)); }
    catch (Exception error) { return ValueTask.FromException<int>(error); }
  }

  public override void CopyTo(Stream destination, int bufferSize)
  {
    ValidateCopyToArguments(destination, bufferSize);
    BeginRead();
    try
    {
      var rest = Rest();
      destination.Write(rest.Span);
      position += rest.Length;
    }
    finally { EndRead(); }
  }

  public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
  {
    ValidateCopyToArguments(destination, bufferSize);
    cancellationToken.ThrowIfCancellationRequested();
    BeginRead();
    try
    {
      var rest = Rest();
      await destination.WriteAsync(rest, cancellationToken).ConfigureAwait(false);
      position += rest.Length;
    }
    finally { EndRead(); }
  }

  ReadOnlyMemory<byte> Rest()
  {
    if (!verified)
    {
      if (checksum != null)
        WireBlobs.ExpectChecksum(name, checksum, XxHash3.HashToUInt64(content.Span));
      verified = true;
    }
    return content[position..];
  }

  // A concurrent Dispose must not return the buffer while a read or a copy still uses it.
  void BeginRead()
  {
    var previous = Interlocked.CompareExchange(ref state, Reading, 0);
    ObjectDisposedException.ThrowIf((previous & Disposed) != 0, this);
    if (previous != 0)
      throw new InvalidOperationException("A read is already in progress on this download.");
  }

  void EndRead()
  {
    if ((Interlocked.And(ref state, ~Reading) & Disposed) != 0)
      buffer?.Dispose();
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing && Interlocked.Or(ref state, Disposed) == 0)
      buffer?.Dispose();
    base.Dispose(disposing);
  }
}
