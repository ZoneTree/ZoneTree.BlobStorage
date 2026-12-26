using System.Security.Cryptography;

namespace ZoneTree.BlobStorage.Client;

/// <summary>Encrypts contents, a piece at a time, as <see cref="EncryptedLayout"/> describes them.</summary>
internal sealed class PieceEncryptor(byte[] key, int run) : IDisposable
{
  readonly AesGcm cipher = new(key, EncryptedLayout.TagLength);
  long piece;

  /// <summary>Encrypts the next piece, and returns how many bytes it takes.</summary>
  internal int Encrypt(ReadOnlySpan<byte> plain, bool last, Span<byte> output)
  {
    Span<byte> place = stackalloc byte[EncryptedLayout.PlaceLength];
    EncryptedLayout.WritePlace(place, run, piece++, last);
    // The nonces are random, as an upload of a part can be repeated with other bytes.
    var nonce = output[..EncryptedLayout.NonceLength];
    RandomNumberGenerator.Fill(nonce);
    cipher.Encrypt(nonce, plain, output.Slice(EncryptedLayout.NonceLength, plain.Length),
        output.Slice(EncryptedLayout.NonceLength + plain.Length, EncryptedLayout.TagLength), place);
    return plain.Length + EncryptedLayout.Overhead;
  }

  /// <summary>Encrypts whole contents into a buffer that has room for them, and returns how many bytes they take.</summary>
  internal static int EncryptAll(byte[] key, int run, ReadOnlySpan<byte> content, Span<byte> output)
  {
    using var pieces = new PieceEncryptor(key, run);
    var written = 0;
    do
    {
      var plain = content[..Math.Min(content.Length, EncryptedLayout.PieceSize)];
      content = content[plain.Length..];
      written += pieces.Encrypt(plain, content.IsEmpty, output[written..]);
    }
    while (!content.IsEmpty);
    return written;
  }

  public void Dispose() => cipher.Dispose();
}

/// <summary>Reads contents from a stream or from memory, and gives them encrypted. It does not close the stream.</summary>
internal sealed class EncryptingStream : Stream
{
  readonly Stream source;
  readonly PieceEncryptor pieces;
  readonly byte[] output = new byte[EncryptedLayout.StoredPieceSize];
  ReadOnlyMemory<byte> memory;
  byte[] current, next;
  int currentLength = -1;
  int at, end;
  bool ended;

  internal EncryptingStream(Stream source, byte[] key, int run) : this(key, run)
  {
    this.source = source;
    (current, next) = (new byte[EncryptedLayout.PieceSize], new byte[EncryptedLayout.PieceSize]);
  }

  internal EncryptingStream(ReadOnlyMemory<byte> content, byte[] key, int run) : this(key, run) => memory = content;

  EncryptingStream(byte[] key, int run) => pieces = new PieceEncryptor(key, run);

  /// <summary>How many bytes were encrypted so far.</summary>
  internal long PlainLength { get; private set; }

  async ValueTask EncryptNextAsync(CancellationToken cancellationToken)
  {
    ReadOnlyMemory<byte> plain;
    if (source == null)
    {
      plain = memory[..Math.Min(memory.Length, EncryptedLayout.PieceSize)];
      memory = memory[plain.Length..];
      ended = memory.IsEmpty;
    }
    else
    {
      if (currentLength < 0)
        currentLength = await BlobStreams.FillAsync(source, current, cancellationToken).ConfigureAwait(false);
      // The last piece says that it is, so the source is read one piece ahead.
      var nextLength = currentLength < current.Length ? 0 : await BlobStreams.FillAsync(source, next, cancellationToken).ConfigureAwait(false);
      plain = current.AsMemory(0, currentLength);
      ended = nextLength == 0;
      (current, next, currentLength) = (next, current, nextLength);
    }
    end = pieces.Encrypt(plain.Span, ended, output);
    at = 0;
    PlainLength += plain.Length;
  }

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    if (buffer.IsEmpty)
      return 0;
    if (at == end)
    {
      if (ended)
        return 0;
      await EncryptNextAsync(cancellationToken).ConfigureAwait(false);
    }
    var count = Math.Min(buffer.Length, end - at);
    output.AsMemory(at, count).CopyTo(buffer);
    at += count;
    return count;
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

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      pieces.Dispose();
    base.Dispose(disposing);
  }
}
