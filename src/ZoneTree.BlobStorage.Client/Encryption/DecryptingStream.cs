using System.Security.Cryptography;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// The content of a download of an encrypted blob. It gives no byte of a piece before the whole piece was checked. A read
/// that was cancelled loses nothing, so the next one goes on.
/// </summary>
internal sealed class DecryptingStream : Stream
{
  readonly string what;
  readonly Stream source;
  readonly EncryptedLayout layout;
  readonly AesGcm cipher;
  readonly byte[] stored, plain;
  // The encrypted bytes to read, and where the next piece is.
  long rest;
  int run;
  long piece;
  int skip;
  // The bytes of the next piece read so far, and those of the last one not yet given.
  int filled;
  int at, end;
  long position;
  int reading;
  bool disposed;

  internal DecryptingStream(string what, Stream source, byte[] key, EncryptedLayout layout, EncryptedRange range)
  {
    this.what = what;
    this.source = source;
    this.layout = layout;
    cipher = new AesGcm(key, EncryptedLayout.TagLength);
    Length = range.PlainLength;
    (rest, run, piece, skip) = (range.Length, range.Run, range.Piece, range.Skip);
    var buffer = (int)Math.Min(rest, EncryptedLayout.StoredPieceSize);
    stored = new byte[buffer];
    plain = new byte[Math.Max(0, buffer - EncryptedLayout.Overhead)];
  }

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length { get; }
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
      while (!buffer.IsEmpty && at == end && rest != 0)
      {
        var length = PieceLength();
        while (filled < length)
          Filled(source.Read(stored.AsSpan(filled, length - filled)));
        Decrypt(length);
      }
      return Take(buffer);
    }
    finally { Volatile.Write(ref reading, 0); }
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
      => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    BeginRead();
    try
    {
      while (!buffer.IsEmpty && at == end && rest != 0)
      {
        var length = PieceLength();
        while (filled < length)
          Filled(await source.ReadAsync(stored.AsMemory(filled, length - filled), cancellationToken).ConfigureAwait(false));
        Decrypt(length);
      }
      return Take(buffer.Span);
    }
    finally { Volatile.Write(ref reading, 0); }
  }

  void BeginRead()
  {
    if (Interlocked.Exchange(ref reading, 1) != 0)
      throw new InvalidOperationException("A read is already in progress on this download.");
    if (!Volatile.Read(ref disposed))
      return;
    Volatile.Write(ref reading, 0);
    throw new ObjectDisposedException(nameof(BlobDownload));
  }

  int PieceLength()
      => (int)Math.Min(EncryptedLayout.StoredPieceSize, layout.Runs[run].StoredSize - piece * EncryptedLayout.StoredPieceSize);

  void Filled(int count)
      => filled += count != 0 ? count : throw new BlobCorruptionException($"The download of {what} ended after {position} of its {Length} bytes.");

  void Decrypt(int length)
  {
    var last = piece == layout.Runs[run].LastPiece;
    Span<byte> place = stackalloc byte[EncryptedLayout.PlaceLength];
    EncryptedLayout.WritePlace(place, layout.Runs[run].Number, piece, last);
    var size = length - EncryptedLayout.Overhead;
    try
    {
      cipher.Decrypt(stored.AsSpan(0, EncryptedLayout.NonceLength), stored.AsSpan(EncryptedLayout.NonceLength, size),
          stored.AsSpan(length - EncryptedLayout.TagLength, EncryptedLayout.TagLength), plain.AsSpan(0, size), place);
    }
    catch (AuthenticationTagMismatchException)
    {
      throw new BlobCorruptionException($"The encrypted contents of {what} were changed or cut off.");
    }
    rest -= length;
    filled = 0;
    (run, piece) = last ? (run + 1, 0) : (run, piece + 1);
    // A range ends within its last piece.
    at = skip;
    end = (int)Math.Min(size, skip + Length - position);
    skip = 0;
  }

  int Take(Span<byte> buffer)
  {
    var count = Math.Min(buffer.Length, end - at);
    plain.AsSpan(at, count).CopyTo(buffer);
    at += count;
    position += count;
    return count;
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
    {
      Volatile.Write(ref disposed, true);
      source.Dispose();
      cipher.Dispose();
    }
    base.Dispose(disposing);
  }
}
