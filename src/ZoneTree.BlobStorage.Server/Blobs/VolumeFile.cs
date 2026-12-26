using Microsoft.Win32.SafeHandles;
using ZoneTree.AbstractFileStream;

namespace ZoneTree.BlobStorage.Server;

/// <summary>A volume's file, read and written at positions by many callers at once.</summary>
internal abstract class VolumeFile : IDisposable
{
  /// <summary>Opens a volume's file, or creates it.</summary>
  /// <exception cref="IOException">The file cannot be opened, or exists when it is created.</exception>
  internal static VolumeFile Open(IFileStreamProvider files, string path, bool create)
      => files is LocalFileStreamProvider ? new LocalVolumeFile(path, create) : new StreamVolumeFile(files, path, create);

  internal abstract long Length { get; }

  internal abstract void SetLength(long length);

  internal abstract void WriteAt(long offset, ReadOnlySpan<byte> bytes);

  internal abstract int Read(long offset, Span<byte> buffer);

  /// <summary>Writes bytes at a position, the second ones after the first.</summary>
  internal abstract ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second, CancellationToken cancellationToken);

  /// <summary>Reads bytes at a position, as many as the buffer holds unless the file ends first, and returns how many.</summary>
  internal abstract ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);

  /// <summary>Makes the completed writes durable.</summary>
  internal abstract void Flush();

  public abstract void Dispose();
}

/// <summary>A volume's file on the local file system, with positional reads and writes that run at once.</summary>
internal sealed class LocalVolumeFile : VolumeFile
{
  readonly SafeFileHandle Handle;

  internal LocalVolumeFile(string path, bool create)
  {
    Handle = File.OpenHandle(path, create ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite,
        FileShare.Read | FileShare.Delete, FileOptions.Asynchronous);
  }

  internal override long Length => RandomAccess.GetLength(Handle);

  internal override void SetLength(long length) => RandomAccess.SetLength(Handle, length);

  internal override void WriteAt(long offset, ReadOnlySpan<byte> bytes) => RandomAccess.Write(Handle, bytes, offset);

  internal override int Read(long offset, Span<byte> buffer)
  {
    var total = 0;
    while (total < buffer.Length)
    {
      var read = RandomAccess.Read(Handle, buffer[total..], offset + total);
      if (read == 0)
        break;
      total += read;
    }
    return total;
  }

  internal override ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second, CancellationToken cancellationToken)
      => second.IsEmpty
          ? RandomAccess.WriteAsync(Handle, first, offset, cancellationToken)
          : RandomAccess.WriteAsync(Handle, [first, second], offset, cancellationToken);

  internal override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
  {
    var total = 0;
    while (total < buffer.Length)
    {
      var read = await RandomAccess.ReadAsync(Handle, buffer[total..], offset + total, cancellationToken).ConfigureAwait(false);
      if (read == 0)
        break;
      total += read;
    }
    return total;
  }

  internal override void Flush() => RandomAccess.FlushToDisk(Handle);

  public override void Dispose() => Handle.Dispose();
}

/// <summary>A volume's file from a file stream provider, one call at a time.</summary>
internal sealed class StreamVolumeFile : VolumeFile
{
  readonly IFileStream Stream;
  readonly Lock Gate = new();

  internal StreamVolumeFile(IFileStreamProvider files, string path, bool create)
  {
    Stream = files.CreateFileStream(path, create ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
  }

  internal override long Length
  {
    get
    {
      lock (Gate)
        return Stream.Length;
    }
  }

  internal override void SetLength(long length)
  {
    lock (Gate)
      Stream.SetLength(length);
  }

  internal override ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second, CancellationToken cancellationToken)
  {
    lock (Gate)
    {
      Stream.Position = offset;
      Stream.Write(first.Span);
      Stream.Write(second.Span);
    }
    return ValueTask.CompletedTask;
  }

  internal override void WriteAt(long offset, ReadOnlySpan<byte> bytes)
  {
    lock (Gate)
    {
      Stream.Position = offset;
      Stream.Write(bytes);
    }
  }

  internal override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
      => ValueTask.FromResult(Read(offset, buffer.Span));

  internal override int Read(long offset, Span<byte> buffer)
  {
    var total = 0;
    lock (Gate)
    {
      if (offset >= Stream.Length)
        return 0;
      Stream.Position = offset;
      while (total < buffer.Length)
      {
        var read = Stream.Read(buffer[total..]);
        if (read == 0)
          break;
        total += read;
      }
    }
    return total;
  }

  internal override void Flush()
  {
    lock (Gate)
      Stream.Flush(flushToDisk: true);
  }

  public override void Dispose()
  {
    lock (Gate)
      Stream.Dispose();
  }
}
