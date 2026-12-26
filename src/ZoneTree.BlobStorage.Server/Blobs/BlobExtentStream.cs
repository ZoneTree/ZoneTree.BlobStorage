using System.Buffers;
using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobExtentStream : Stream
{
  // The blocks a read of the volume takes at most.
  const int ReadBlocks = 16;

  readonly LocalVolumes Volumes;
  readonly BlobVolume Volume;
  readonly byte[] Key;
  readonly Guid WriteId;
  readonly int Index;
  readonly BlobExtentLocation Location;
  readonly long End;
  long position;
  byte[] header;
  ExtentHeader readHeader;
  byte[] buffer;
  long bufferStart;
  int bufferLength;
  int disposed;
  BlobActivity activity;
  StreamCount count;
  string failure;

  BlobExtentStream(LocalVolumes volumes, BlobVolume volume, byte[] key, Guid writeId, int index, BlobExtentLocation location, long offset, long count)
  {
    Volumes = volumes;
    Volume = volume;
    Key = key;
    WriteId = writeId;
    Index = index;
    Location = location;
    position = offset;
    End = offset + count;
  }

  internal static BlobExtentStream Open(LocalVolumes volumes, long container, byte[] key, Guid writeId, int index, BlobExtentLocation location,
      long offset, long count, BlobActivity activity = null, StreamCount counted = default)
  {
    if (!BlobKeys.IsBlobKey(key))
      throw new ArgumentException("A read of an extent names the key its blob's extents name, as its layout gave it.", nameof(key));
    if (location.HeaderLength is <= 0 or > BlobExtentFormat.MaximumHeaderLength || location.Offset < BlobVolume.HeaderSize ||
        location.PayloadLength is < 0 or > BlobExtentFormat.MaximumPayload || offset < 0 || count < 0 || count > location.PayloadLength - offset)
      throw new ArgumentOutOfRangeException(nameof(offset), offset, "The range is not in the extent.");
    var volume = volumes.Find(container, location.Volume)
        ?? throw new BlobCorruptionException($"Missing volume {location.Volume} of container {container}.");
    if (!volume.TryAcquire())
      throw new BlobCorruptionException($"Volume {location.Volume} of container {container} is being deleted.");
    return new BlobExtentStream(volumes, volume, key, writeId, index, location, offset, count) { activity = activity, count = counted };
  }

  /// <summary>Reads a range of an extent and checks the blocks it is in.</summary>
  /// <exception cref="SocketProtocolException">The extent cannot be read, or fails its checksums.</exception>
  internal static void ReadRange(LocalVolumes volumes, long container, byte[] key, Guid writeId, int index, BlobExtentLocation location,
      long offset, Span<byte> destination)
  {
    using var extent = Open(volumes, container, key, writeId, index, location, offset, destination.Length);
    if (offset % BlobExtentFormat.BlockSize == 0 &&
        (destination.Length % BlobExtentFormat.BlockSize == 0 || extent.End == location.PayloadLength))
      extent.ReadBlocksInto(destination);
    else
      extent.ReadExactly(destination);
  }

  // Whole blocks are checked where they land, without a buffer in between.
  void ReadBlocksInto(Span<byte> destination)
  {
    if (destination.IsEmpty)
      return;
    try
    {
      ReadHeader();
      var first = (int)(position / BlobExtentFormat.BlockSize);
      var last = (int)((End - 1) / BlobExtentFormat.BlockSize);
      CheckBlocks(new(first, last, position, destination.Length), Volume.Read(Location.PayloadOffset + position, destination), destination);
      position = End;
      Volumes.CountRead(destination.Length);
    }
    catch (Exception error) when (error is not SocketProtocolException)
    {
      throw new SocketProtocolException(WireErrors.CodeOf(error), error.Message);
    }
  }

  void ReadHeader()
  {
    if (header != null)
      return;
    var bytes = new byte[Location.HeaderLength];
    CheckHeader(bytes, Volume.Read(Location.Offset, bytes));
  }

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
    if (destination.IsEmpty || position >= End)
      return 0;
    try
    {
      if (NeedsBuffer)
      {
        ReadHeader();
        var range = PrepareBuffer();
        CheckBlocks(range, Volume.Read(Location.PayloadOffset + range.Start, buffer.AsSpan(0, range.Length)), buffer);
        Buffered(range);
      }
      return CopyBytes(destination);
    }
    catch (Exception error) when (error is not SocketProtocolException and not OperationCanceledException)
    {
      throw new SocketProtocolException(failure = WireErrors.CodeOf(error), error.Message);
    }
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
  {
    if (destination.IsEmpty || position >= End)
      return 0;
    try
    {
      if (NeedsBuffer)
      {
        if (header == null)
        {
          var bytes = new byte[Location.HeaderLength];
          CheckHeader(bytes, await Volume.ReadAsync(Location.Offset, bytes, cancellationToken).ConfigureAwait(false));
        }
        var range = PrepareBuffer();
        var read = await Volume.ReadAsync(Location.PayloadOffset + range.Start, buffer.AsMemory(0, range.Length), cancellationToken)
            .ConfigureAwait(false);
        CheckBlocks(range, read, buffer);
        Buffered(range);
      }
      return CopyBytes(destination.Span);
    }
    catch (Exception error) when (error is not SocketProtocolException and not OperationCanceledException)
    {
      throw new SocketProtocolException(failure = WireErrors.CodeOf(error), error.Message);
    }
  }

  bool NeedsBuffer => position < bufferStart || position >= bufferStart + bufferLength;

  int CopyBytes(Span<byte> destination)
  {
    var offset = (int)(position - bufferStart);
    var read = (int)Math.Min(Math.Min(bufferLength - offset, destination.Length), End - position);
    buffer.AsSpan(offset, read).CopyTo(destination);
    position += read;
    Volumes.CountRead(read);
    return read;
  }

  readonly record struct BlockRange(int First, int Last, long Start, int Length);

  BlockRange PrepareBuffer()
  {
    var firstBlock = (int)(position / BlobExtentFormat.BlockSize);
    var lastBlock = (int)((End - 1) / BlobExtentFormat.BlockSize);
    lastBlock = Math.Min(lastBlock, firstBlock + ReadBlocks - 1);
    var start = (long)firstBlock * BlobExtentFormat.BlockSize;
    var length = (int)(Math.Min(Location.PayloadLength, (long)(lastBlock + 1) * BlobExtentFormat.BlockSize) - start);
    buffer ??= ArrayPool<byte>.Shared.Rent(ReadBlocks * BlobExtentFormat.BlockSize);
    bufferLength = 0;
    return new(firstBlock, lastBlock, start, length);
  }

  void CheckBlocks(BlockRange range, int read, ReadOnlySpan<byte> bytes)
  {
    var (firstBlock, lastBlock, start, length) = range;
    if (read != length)
      throw Corrupt($"its copy of volume {Location.Volume} ends before its bytes do");
    for (var block = firstBlock; block <= lastBlock; ++block)
    {
      var at = (int)((long)block * BlobExtentFormat.BlockSize - start);
      var size = (int)Math.Min(BlobExtentFormat.BlockSize, Location.PayloadLength - (long)block * BlobExtentFormat.BlockSize);
      if (!BlobExtentFormat.BlockMatches(header, readHeader, block, bytes.Slice(at, size)))
        throw Corrupt($"block {block} of the extent fails its checksum");
    }
  }

  void Buffered(BlockRange range)
  {
    bufferStart = range.Start;
    bufferLength = range.Length;
  }

  void CheckHeader(byte[] bytes, int read)
  {
    // A part's extents are of the upload's version, whatever name its client gave; a blob's in one request name it.
    if (read != bytes.Length || !BlobExtentFormat.TryRead(bytes, out var parsed) || parsed.Length != Location.HeaderLength ||
        parsed.WriteId != WriteId || parsed.Index != Index || parsed.PayloadLength != Location.PayloadLength ||
        (!BlobExtentFormat.IsPartIndex(Index) && !BlobExtentFormat.Holds(bytes, parsed, Key)))
      throw Corrupt("the extent's header fails its checksum or names another blob");
    header = bytes;
    readHeader = parsed;
  }

  BlobCorruptionException Corrupt(string what)
      => new($"The {BlobKeys.Describe(Key)} is corrupt in volume {Location.Volume}: {what}.");

  protected override void Dispose(bool disposing)
  {
    if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
    {
      Volume.Release();
      activity?.End();
      count.End(failure, position >= End);
      if (buffer != null)
        ArrayPool<byte>.Shared.Return(buffer);
      buffer = null;
    }
    base.Dispose(disposing);
  }
}
