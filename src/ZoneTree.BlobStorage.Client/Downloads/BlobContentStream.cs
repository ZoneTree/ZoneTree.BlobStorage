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
  // The reads and the lease of the download.
  [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
      Justification = "Disposed once the reads in flight ended, by the work Dispose leaves the client.")]
  readonly BlobReadAhead ReadAhead;
  readonly BlobDownloadLease Lease;
  BlobSegment current;
  RentedBuffer bytes;
  const int Reading = 1, Disposed = 2;
  int at;
  long position;
  int state;

  BlobContentStream(RemoteBlobContainer container, string name, BlobLayout layout, Guid lease, BlobDownloadChecks checks)
  {
    Name = name;
    Layout = layout;
    Checks = checks;
    Owner = container.Storage.Work;
    Lease = new BlobDownloadLease(container, lease, name, layout);
    var copies = new BlobCopyReader(container.Storage, container.Id, name, layout);
    var partLayout = Lease.PartAsync;
    ReadAhead = new BlobReadAhead(token => BlobSegments.OfAsync(layout, partLayout, token), copies.ReadAsync);
  }

  /// <summary>
  /// The stream of a download's layout: of the bytes the layout holds, or of extents read under its lease. A layout it
  /// cannot read has its lease released.
  /// </summary>
  /// <exception cref="BlobCorruptionException">The checksums of the blob's parts do not make the blob's.</exception>
  internal static Stream Open(RemoteBlobContainer container, string name, BlobLayout layout, Guid lease)
  {
    if (layout.HoldsBytes)
    {
      if (layout.Bytes.Length != layout.Length)
      {
        layout.Buffer?.Dispose();
        throw new BlobCorruptionException($"The download of blob '{name}' has {layout.Bytes.Length} of its {layout.Length} bytes.");
      }
      return new BlobBytesStream(name, layout.Bytes,
          layout.Offset == 0 && layout.Length == layout.Properties.Size ? layout.Properties.Checksum : null, layout.Buffer);
    }
    BlobDownloadChecks checks;
    try
    {
      checks = new BlobDownloadChecks(name, layout);
    }
    catch (BlobCorruptionException)
    {
      container.Storage.Work.Finish($"releases the lease of a download of blob '{name}'", () => BlobDownloadLease.ReleaseAsync(container, lease));
      throw;
    }
    return new BlobContentStream(container, name, layout, lease, checks);
  }

  /// <summary>The parts of the whole blob, in order, for one that was uploaded in parts; null otherwise.</summary>
  internal IReadOnlyList<BlobPartSummary> Parts => Layout.Appended ? null : Layout.Parts;

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => Layout.Length;
  public override long Position { get => position; set => throw new NotSupportedException(); }
  public override void Flush() { }
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

  public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

  public override int Read(Span<byte> buffer)
  {
    BeginRead();
    try
    {
      if (buffer.IsEmpty || position >= Layout.Length)
        return 0;
      if (bytes == null)
        StartSegment(ReadAhead.Next());
      return CopyBytes(buffer);
    }
    finally { EndRead(); }
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    BeginRead();
    try
    {
      if (buffer.IsEmpty || position >= Layout.Length)
        return 0;
      if (bytes == null)
        StartSegment(await ReadAhead.NextAsync(cancellationToken).ConfigureAwait(false));
      return CopyBytes(buffer.Span);
    }
    finally { EndRead(); }
  }

  // A concurrent Dispose can cancel I/O but must not return a buffer still in use.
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
      bytes?.Dispose();
  }

  void StartSegment((BlobSegment Segment, RentedBuffer Bytes)? next)
  {
    (current, bytes) = next ?? throw new BlobCorruptionException(
        $"The download of blob '{Name}' ended after {position} of its {Layout.Length} bytes.");
    at = 0;
    Checks.Started(current);
  }

  int CopyBytes(Span<byte> buffer)
  {
    var available = bytes.Array.AsSpan(at, current.Count - at);
    var count = Math.Min(available.Length, buffer.Length);
    available[..count].CopyTo(buffer);
    Checks.Read(buffer[..count]);
    at += count;
    if (at == current.Count)
    {
      bytes.Dispose();
      bytes = null;
      Checks.Ended(current);
    }
    position += count;
    if (position == Layout.Length)
      Checks.Completed();
    return count;
  }

  protected override void Dispose(bool disposing)
  {
    var previous = disposing ? Interlocked.Or(ref state, Disposed) : Disposed;
    if ((previous & Disposed) == 0)
    {
      if ((previous & Reading) == 0)
        bytes?.Dispose();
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
