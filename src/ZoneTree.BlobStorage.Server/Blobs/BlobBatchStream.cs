using System.Buffers.Binary;
using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Many blobs in one stream, in the order of the names asked for: for each, the length of its entry as four
/// little-endian bytes, then the entry <see cref="BlobDownloads.WriteEntry"/> writes. The stream ends early once it
/// carried <see cref="WireBlobs.BatchBytes"/>, so its reader can always take it whole. It then asks for the rest.
/// </summary>
internal sealed class BlobBatchStream(BlobContainerStore store, BlobContainerStore.Lease lease, string[] names,
    BlobActivity activity = null, StreamCount count = default) : Stream
{
  readonly WireOutput output = WireOutput.Take();
  int next;
  int at;
  long carried;
  bool disposed;
  string failure;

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

  public override int Read(Span<byte> destination)
  {
    try
    {
      if (at == output.Written.Length)
        Fill(destination.Length);
    }
    catch (Exception error) when (error is not SocketProtocolException)
    {
      throw new SocketProtocolException(failure = WireErrors.CodeOf(error), error.Message);
    }
    var ready = output.Written.Span[at..];
    var count = Math.Min(ready.Length, destination.Length);
    ready[..count].CopyTo(destination);
    at += count;
    return count;
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return ValueTask.FromResult(Read(destination.Span));
  }

  void Fill(int length)
  {
    store.Core.ThrowIfDeleted();
    output.Truncate(0);
    at = 0;
    var (blobs, bytes) = (0, 0L);
    while (next < names.Length && output.Written.Length < length && carried + output.Written.Length < WireBlobs.BatchBytes)
    {
      var start = output.Written.Length;
      output.GetSpan(sizeof(uint));
      output.Advance(sizeof(uint));
      if (store.Downloads.WriteEntry(output, names[next++]) is { } size)
      {
        ++blobs;
        bytes += size;
      }
      BinaryPrimitives.WriteInt32LittleEndian(output.Written.Span[start..], output.Written.Length - start - sizeof(uint));
    }
    carried += output.Written.Length;
    store.Core.Counts.Downloaded(bytes, blobs);
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing && !disposed)
    {
      disposed = true;
      count.End(failure, at == output.Written.Length && (next == names.Length || carried >= WireBlobs.BatchBytes));
      output.Dispose();
      lease.Dispose();
      activity?.End();
    }
    base.Dispose(disposing);
  }
}
