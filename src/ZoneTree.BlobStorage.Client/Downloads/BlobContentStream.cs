using System.Diagnostics.CodeAnalysis;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BlobContentStream : Stream
{
  readonly string Name;
  readonly BlobLayout Layout;
  readonly BlobDownloadChecks Checks;
  // The client's background work, which ends the download's reads and releases its lease as it is disposed.
  readonly BackgroundWork Owner;
  // The reads and the lease of a download from the server; none for a blob held inline.
  [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
      Justification = "Disposed once the reads in flight ended, by the work Dispose leaves the client.")]
  readonly BlobReadAhead ReadAhead;
  readonly BlobDownloadLease Lease;
  BlobSegment current;
  byte[] bytes;
  int at;
  long position;
  int disposed;

  BlobContentStream(RemoteBlobContainer container, string name, BlobLayout layout, Guid lease, BlobDownloadChecks checks)
  {
    Name = name;
    Layout = layout;
    Checks = checks;
    Owner = container.Storage.Work;
    if (!ReadsExtents(layout))
      return;
    Lease = new BlobDownloadLease(container, lease, name, layout);
    var copies = new BlobCopyReader(container.Storage, container.Id, name, layout);
    var partLayout = Lease.PartAsync;
    ReadAhead = new BlobReadAhead(token => BlobSegments.OfAsync(layout, partLayout, token), copies.ReadAsync);
  }

  static bool ReadsExtents(BlobLayout layout) => layout.Extents != null || layout.Parts != null;

  /// <summary>The stream of a download's layout, read under its lease; a layout it cannot read has its lease released.</summary>
  /// <exception cref="BlobCorruptionException">The checksums of the blob's parts do not make the blob's.</exception>
  internal static BlobContentStream Open(RemoteBlobContainer container, string name, BlobLayout layout, Guid lease)
  {
    BlobDownloadChecks checks;
    try
    {
      checks = new BlobDownloadChecks(name, layout);
    }
    catch (BlobCorruptionException) when (ReadsExtents(layout))
    {
      container.Storage.Work.Finish($"releases the lease of a download of blob '{name}'", () => BlobDownloadLease.ReleaseAsync(container, lease));
      throw;
    }
    return new BlobContentStream(container, name, layout, lease, checks);
  }

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => Layout.Length;
  public override long Position { get => position; set => throw new NotSupportedException(); }
  public override void Flush() { }
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

  // Stream.Read is synchronous. Only a remote read-ahead miss needs to wait.
  public override int Read(byte[] buffer, int offset, int count)
  {
    var read = ReadAsync(buffer.AsMemory(offset, count));
    return read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  /// <exception cref="BlobCorruptionException">The bytes do not have their checksum, no copy of them can be read, or the range ended early.</exception>
  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    if (buffer.IsEmpty || position >= Layout.Length)
      return 0;
    int count;
    if (ReadAhead == null)
    {
      var available = Layout.Bytes.Span[(int)position..];
      count = Math.Min(available.Length, buffer.Length);
      available[..count].CopyTo(buffer.Span);
      Checks.Read(buffer.Span[..count]);
    }
    else
    {
      while (bytes == null || at == bytes.Length)
      {
        var next = await ReadAhead.NextAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new BlobCorruptionException($"The download of blob '{Name}' ended after {position} of its {Layout.Length} bytes.");
        (current, bytes, at) = (next.Segment, next.Bytes, 0);
        Checks.Started(current);
      }
      count = Math.Min(bytes.Length - at, buffer.Length);
      bytes.AsSpan(at, count).CopyTo(buffer.Span);
      at += count;
      Checks.Read(buffer.Span[..count]);
      if (at == bytes.Length)
        Checks.Ended(current);
    }
    position += count;
    if (position == Layout.Length)
      Checks.Completed();
    return count;
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing && Interlocked.Exchange(ref disposed, 1) == 0 && ReadAhead != null)
    {
      ReadAhead.Cancel();
      Lease.Cancel();
      var readAhead = ReadAhead;
      var lease = Lease;
      // The reads in flight end, and the lease is released, before the client's connections close.
      Owner.Finish($"ends the download of blob '{Name}'", async () =>
      {
        await readAhead.DisposeAsync().ConfigureAwait(false);
        await lease.ReleaseAsync().ConfigureAwait(false);
      });
    }
    base.Dispose(disposing);
  }
}
