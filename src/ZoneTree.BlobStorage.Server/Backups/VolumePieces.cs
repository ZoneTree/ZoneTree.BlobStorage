using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Cuts volumes into the pieces that backups store. A volume only grows until it is sealed, so its pieces never change
/// and a later backup adds those after them.
/// </summary>
/// <remarks>A piece ends with the XxHash3 of its name and its bytes, so that one in the place of another shows too.</remarks>
internal static class VolumePieces
{
  internal const int TrailerLength = sizeof(ulong);
  internal const int PieceSize = 64 * 1024 * 1024;
  // The backups of a volume that fills slowly would leave as many pieces as there are backups. So a new piece takes in
  // smaller ones before it, up to this size, which sends no byte more than a few times.
  const int SmallSize = 1024 * 1024;
  const int BufferSize = 256 * 1024;

  /// <summary>
  /// Covers a volume up to a length, with the pieces a location has as far as it can.
  /// </summary>
  /// <param name="length">The length.</param>
  /// <param name="stored">The ends of the longest stored pieces, by their starts.</param>
  internal static List<(VolumePiece Piece, bool IsStored)> Plan(long length, IReadOnlyDictionary<long, long> stored)
  {
    var pieces = new List<(VolumePiece Piece, bool IsStored)>();
    for (var position = 0L; position < length; position = pieces[^1].Piece.End)
    {
      if (stored != null && stored.TryGetValue(position, out var end))
      {
        pieces.Add((new(position, end), true));
        continue;
      }
      var window = position / PieceSize * PieceSize;
      var piece = new VolumePiece(position, Math.Min(length, window + PieceSize));
      while (pieces.Count != 0 && pieces[^1].Piece is var before && before.Start >= window && before.Length <= Math.Min(SmallSize, piece.Length))
      {
        piece = piece with { Start = before.Start };
        pieces.RemoveAt(pieces.Count - 1);
      }
      pieces.Add((piece, false));
    }
    return pieces;
  }

  static XxHash3 HashOf(string name)
  {
    var hash = new XxHash3();
    hash.Append(Encoding.UTF8.GetBytes(name));
    return hash;
  }

  /// <summary>Reads a piece from the file of its volume, no faster than a rate allows, and its trailer after it.</summary>
  internal sealed class Source(SafeFileHandle file, string name, VolumePiece piece, RateLimit rate) : Stream
  {
    readonly XxHash3 hash = HashOf(name);
    long position = piece.Start;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      if (buffer.Length == 0)
        return 0;
      if (position < piece.End)
      {
        var count = await RandomAccess.ReadAsync(file, buffer[..(int)Math.Min(buffer.Length, piece.End - position)], position, cancellationToken)
            .ConfigureAwait(false);
        if (count == 0)
          throw new IOException($"A volume ends at byte {position}, before the end of '{name}'.");
        hash.Append(buffer.Span[..count]);
        position += count;
        await rate.WaitAsync(count, cancellationToken).ConfigureAwait(false);
        return count;
      }
      var trailer = new byte[TrailerLength];
      BinaryPrimitives.WriteUInt64LittleEndian(trailer, hash.GetCurrentHashAsUInt64());
      var sent = (int)(position - piece.End);
      var rest = trailer.AsMemory(sent, Math.Min(buffer.Length, TrailerLength - sent));
      rest.CopyTo(buffer);
      position += rest.Length;
      return rest.Length;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }

  /// <summary>
  /// Reads a stored piece whole, and writes the bytes before a length to the file of its volume unless that is null.
  /// Returns false if the piece is damaged, also after writing some of it.
  /// </summary>
  internal static async Task<bool> TryReadAsync(Stream content, string name, VolumePiece piece, SafeFileHandle file, long length, CancellationToken token)
  {
    var hash = HashOf(name);
    var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    try
    {
      for (var position = piece.Start; position < piece.End;)
      {
        var part = buffer.AsMemory(0, (int)Math.Min(BufferSize, piece.End - position));
        if (await content.ReadAtLeastAsync(part, part.Length, throwOnEndOfStream: false, token).ConfigureAwait(false) != part.Length)
          return false;
        hash.Append(part.Span);
        if (file != null && position < length)
          await RandomAccess.WriteAsync(file, part[..(int)Math.Min(part.Length, length - position)], position, token).ConfigureAwait(false);
        position += part.Length;
      }
      // One byte more than the trailer shows a piece that goes on.
      var trailer = buffer.AsMemory(0, TrailerLength + 1);
      return await content.ReadAtLeastAsync(trailer, trailer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false) == TrailerLength &&
          BinaryPrimitives.ReadUInt64LittleEndian(trailer.Span) == hash.GetCurrentHashAsUInt64();
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }
}
