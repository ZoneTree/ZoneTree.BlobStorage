using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using ZoneTree.AbstractFileStream;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A local volume of extents. Concurrent writes share flushes. Sealing the volume releases unused space.
/// Deletion waits for all active readers and writers to release their leases.
/// </summary>
/// <remarks>
/// The file starts with a header of <see cref="HeaderSize"/> bytes: uint64 magic, uint32 format, uint32 zero,
/// long container id, long volume number, long size, long ticks created, and uint64 checksum of what comes
/// before it; little-endian, with an XxHash3 checksum. The extents follow it.
/// </remarks>
internal sealed class BlobVolume
{
  internal const int HeaderSize = 4096;
  const ulong Magic = 0x31304C4F5642545A;
  const uint Format = 1;
  const int HeaderFields = 48;
  // The file grows by this much at most when a write reaches its end, so a flush seldom writes its length.
  const long GrowthStep = 64L * 1024 * 1024;

  readonly VolumeFile File;
  readonly FlushCoalescer Flusher;
  readonly Lock Gate = new();
  readonly Action<BlobVolume> Deleted;
  long written;
  long allocated;
  long sealedEnd = -1;
  int writes;
  int leases;
  bool sealedFlag;
  bool deleting;
  int closed;

  BlobVolume(VolumeFile file, string path, long containerId, long number, long size, long written, bool startSealed,
      Action<BlobVolume> deleted, FlushCounts flushes)
  {
    File = file;
    Path = path;
    ContainerId = containerId;
    Number = number;
    Size = size;
    this.written = written;
    allocated = file.Length;
    sealedFlag = startSealed;
    Deleted = deleted;
    Flusher = new FlushCoalescer(file.Flush, flushes);
  }

  internal long ContainerId { get; }

  internal long Number { get; }

  internal string Path { get; }

  /// <summary>The size the volume's writer fills it to.</summary>
  internal long Size { get; }

  /// <summary>The bytes the volume holds: up to the end of its last write, or its file's length for a volume opened from disk.</summary>
  internal long Length => Interlocked.Read(ref written);

  internal static string FileName(long number) => number.ToString("D10", CultureInfo.InvariantCulture) + ".volume";

  internal static bool TryParseNumber(string path, out long number)
  {
    number = 0;
    var name = System.IO.Path.GetFileName(path);
    return name.EndsWith(".volume", StringComparison.Ordinal) &&
        long.TryParse(name.AsSpan(0, name.Length - ".volume".Length), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
        number > 0;
  }

  /// <summary>The header of a volume.</summary>
  internal static byte[] Header(long containerId, long number, long size)
  {
    var header = new byte[HeaderSize];
    BinaryPrimitives.WriteUInt64LittleEndian(header, Magic);
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), Format);
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), containerId);
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), number);
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), size);
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40), DateTime.UtcNow.Ticks);
    BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(HeaderFields), XxHash3.HashToUInt64(header.AsSpan(0, HeaderFields)));
    return header;
  }

  /// <summary>Creates a volume to write: its file with its header durable, and its name in the directory.</summary>
  internal static BlobVolume Create(IFileStreamProvider files, string directory, long containerId, long number, long size,
      Action<BlobVolume> deleted, FlushCounts flushes = null)
  {
    var path = System.IO.Path.Combine(directory, FileName(number));
    var file = VolumeFile.Open(files, path, create: true);
    try
    {
      file.WriteAt(0, Header(containerId, number, size));
      file.Flush();
      files.SyncDirectory(directory);
      return new BlobVolume(file, path, containerId, number, size, HeaderSize, startSealed: false, deleted, flushes);
    }
    catch
    {
      file.Dispose();
      throw;
    }
  }

  /// <summary>
  /// Opens an existing volume. If the header is damaged, extents can still be read using their checksums.
  /// </summary>
  internal static BlobVolume Open(IFileStreamProvider files, string path, long containerId, long number, IZoneTreeLogger logger,
      Action<BlobVolume> deleted, FlushCounts flushes = null)
  {
    var file = VolumeFile.Open(files, path, create: false);
    try
    {
      var length = file.Length;
      var header = new byte[HeaderFields + sizeof(ulong)];
      var read = file.Read(0, header);
      var valid = read == header.Length &&
          BinaryPrimitives.ReadUInt64LittleEndian(header) == Magic &&
          BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)) == Format &&
          BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(HeaderFields)) == XxHash3.HashToUInt64(header.AsSpan(0, HeaderFields)) &&
          BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16)) == containerId &&
          BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24)) == number;
      if (!valid)
        logger.LogWarning($"The header of blob volume '{path}' cannot be read; its extents are read by their own checksums.");
      var size = valid ? BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32)) : Math.Max(length, HeaderSize);
      return new BlobVolume(file, path, containerId, number, size, Math.Max(length, HeaderSize), startSealed: false, deleted, flushes);
    }
    catch
    {
      file.Dispose();
      throw;
    }
  }

  /// <summary>Leases the volume for a read or a write; false once it is being deleted.</summary>
  internal bool TryAcquire()
  {
    lock (Gate)
    {
      if (deleting)
        return false;
      ++leases;
      return true;
    }
  }

  internal void Release()
  {
    bool delete;
    lock (Gate)
      delete = --leases == 0 && deleting;
    if (delete)
      Delete();
  }

  /// <summary>Writes an extent and protects it before metadata can reference it.</summary>
  /// <exception cref="InvalidOperationException">The volume is sealed, or being deleted.</exception>
  internal async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken,
      VolumeRecovery recovery = null)
  {
    var end = offset + header.Length + payload.Length;
    lock (Gate)
    {
      if (sealedFlag || deleting)
        throw new InvalidOperationException($"Volume {Number} of container {ContainerId} takes no writes.");
      if (offset < HeaderSize)
        throw new ArgumentOutOfRangeException(nameof(offset), offset, "An extent starts after the volume's header.");
      ++leases;
      ++writes;
      if (end > allocated)
      {
        var grown = Math.Max(end, Math.Min(Math.Max(Size, end), allocated + GrowthStep));
        try
        {
          File.SetLength(grown);
          allocated = grown;
        }
        catch
        {
          --writes;
          --leases;
          throw;
        }
      }
    }
    try
    {
      await File.WriteAsync(offset, header, payload, cancellationToken).ConfigureAwait(false);
      if (recovery == null || !recovery.TryLog(this, offset, header, payload, Flusher))
        await Flusher.FlushAsync(header.Length + payload.Length).ConfigureAwait(false);
      long current;
      while ((current = Interlocked.Read(ref written)) < end && Interlocked.CompareExchange(ref written, end, current) != current)
      {
      }
    }
    finally
    {
      EndWrite();
      Release();
    }
  }

  void EndWrite()
  {
    long truncate;
    lock (Gate)
    {
      if (--writes != 0 || !sealedFlag)
        return;
      truncate = sealedEnd;
    }
    Truncate(truncate);
  }

  internal int Read(long offset, Span<byte> buffer) => File.Read(offset, buffer);

  internal ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
      => File.ReadAsync(offset, buffer, cancellationToken);

  /// <summary>
  /// Seals the volume: it takes no more writes, and its file gives back what it took past the end given, which no write
  /// that may still commit passes, or past its last write for -1, once its writes in flight end. Returns the bytes it holds.
  /// </summary>
  internal long Seal(long end)
  {
    bool now;
    long truncate;
    lock (Gate)
    {
      sealedFlag = true;
      sealedEnd = end >= HeaderSize ? end : Interlocked.Read(ref written);
      Interlocked.Exchange(ref written, sealedEnd);
      truncate = sealedEnd;
      now = writes == 0;
    }
    if (now)
      Truncate(truncate);
    return truncate;
  }

  void Truncate(long end)
  {
    if (end < HeaderSize)
      return;
    try
    {
      lock (Gate)
      {
        if (allocated <= end)
          return;
        File.SetLength(end);
        allocated = end;
      }
    }
    catch (Exception error) when (error is IOException or ObjectDisposedException)
    {
      // The file keeps its length; the space past its extents goes with the volume.
    }
  }

  /// <summary>Deletes the volume once no read or write leases it.</summary>
  internal void DeleteWhenReleased()
  {
    bool now;
    lock (Gate)
    {
      if (deleting)
        return;
      deleting = true;
      now = leases == 0;
    }
    if (now)
      Delete();
  }

  void Delete()
  {
    Close();
    Deleted(this);
  }

  /// <summary>Closes the volume's file.</summary>
  internal void Close()
  {
    if (Interlocked.Exchange(ref closed, 1) == 0)
      File.Dispose();
  }
}
