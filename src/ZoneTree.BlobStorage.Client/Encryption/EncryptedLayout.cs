using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ZoneTree.BlobStorage.Client;

/// <summary>The encrypted bytes that a read needs, and where in them it starts.</summary>
/// <param name="Offset">The first encrypted byte.</param>
/// <param name="Length">How many encrypted bytes.</param>
/// <param name="Run">The run of the first piece.</param>
/// <param name="Piece">The first piece in its run.</param>
/// <param name="Skip">The bytes of the first piece that the read skips once it is decrypted.</param>
/// <param name="PlainLength">How many decrypted bytes the read gives.</param>
internal readonly record struct EncryptedRange(long Offset, long Length, int Run, long Piece, int Skip, long PlainLength);

/// <summary>
/// Where the pieces of an encrypted blob are. Contents are encrypted in pieces of 64 KiB, the last one shorter, so that a
/// part of them can be read alone. A run is a sequence of pieces with a last one: a blob, or a part of a multipart upload.
/// </summary>
/// <remarks>
/// A piece is stored as a random nonce, its encrypted bytes and a tag. Its tag also covers the number of its run, its
/// place in the run, and whether it is the last one. Empty contents are one empty piece, so that nothing can be cut off unseen.
/// </remarks>
internal sealed class EncryptedLayout
{
  internal const int PieceSize = 64 * 1024;
  internal const int NonceLength = 12, TagLength = 16;
  internal const int Overhead = NonceLength + TagLength;
  internal const int StoredPieceSize = PieceSize + Overhead;
  internal const int PlaceLength = sizeof(int) + sizeof(long) + 1;
  // Past any blob, so that no sum overflows.
  const long Far = 1L << 60;

  internal readonly record struct Run(int Number, long Start, long StoredSize, long PlainStart, long Size)
  {
    internal long LastPiece => (StoredSize - 1) / StoredPieceSize;
  }

  internal IReadOnlyList<Run> Runs { get; }

  /// <summary>The size of the contents before encryption.</summary>
  internal long Size { get; }

  readonly long storedSize;

  EncryptedLayout(IEnumerable<(int Number, long StoredSize)> runs)
  {
    var list = new List<Run>();
    foreach (var (number, stored) in runs)
    {
      var size = PlainSize(stored);
      list.Add(new(number, storedSize, stored, Size, size));
      storedSize = checked(storedSize + stored);
      Size += size;
    }
    Runs = list;
  }

  /// <summary>The layout of a blob whose contents are one run.</summary>
  /// <exception cref="BlobCorruptionException">No contents take that many bytes.</exception>
  internal static EncryptedLayout OfWhole(long storedSize) => new([(0, storedSize)]);

  /// <summary>The layout of a blob made of parts, with their stored sizes.</summary>
  /// <exception cref="BlobCorruptionException">No part takes that many bytes.</exception>
  internal static EncryptedLayout OfParts(IEnumerable<(int Number, long StoredSize)> parts) => new(parts);

  /// <summary>How many bytes contents take once encrypted.</summary>
  internal static long StoredSize(long size) => size + Overhead * Math.Max(1, (size + PieceSize - 1) / PieceSize);

  /// <summary>How many bytes encrypted contents had before.</summary>
  /// <exception cref="BlobCorruptionException">No contents take that many bytes.</exception>
  internal static long PlainSize(long storedSize)
  {
    var pieces = (storedSize + StoredPieceSize - 1) / StoredPieceSize;
    var last = storedSize - (pieces - 1) * StoredPieceSize;
    return storedSize >= Overhead && last >= Overhead && (last > Overhead || pieces == 1) ? storedSize - pieces * Overhead
        : throw new BlobCorruptionException("Encrypted contents were cut off.");
  }

  /// <summary>What a piece's tag covers besides its bytes: its run, its place in it, and whether it is the last one.</summary>
  internal static void WritePlace(Span<byte> place, int run, long piece, bool last)
  {
    BinaryPrimitives.WriteInt32LittleEndian(place, run);
    BinaryPrimitives.WriteInt64LittleEndian(place[sizeof(int)..], piece);
    place[^1] = last ? (byte)1 : (byte)0;
  }

  /// <summary>The digest of the numbers and stored sizes of the parts, which shows whether one is missing.</summary>
  internal byte[] Digest()
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> entry = stackalloc byte[sizeof(int) + sizeof(long)];
    foreach (var run in Runs)
    {
      BinaryPrimitives.WriteInt32LittleEndian(entry, run.Number);
      BinaryPrimitives.WriteInt64LittleEndian(entry[sizeof(int)..], run.StoredSize);
      hash.AppendData(entry);
    }
    return hash.GetHashAndReset();
  }

  /// <summary>The encrypted range to ask for before the layout is known, which is right for a blob of one run that is long enough.</summary>
  internal static (long Offset, long? Length) Guess(long offset, long? length)
  {
    if (length == 0)
      return (0, 0);
    if (offset >= Far)
      return (offset, length);
    var start = offset / PieceSize * StoredPieceSize;
    return (start, length is null or >= Far ? null : ((offset + length - 1) / PieceSize + 1) * StoredPieceSize - start);
  }

  /// <summary>The encrypted range of a read. One that reaches the end always has the last piece, which proves that it is the end.</summary>
  /// <exception cref="ArgumentOutOfRangeException">The read starts past the end.</exception>
  internal EncryptedRange Map(long offset, long? length)
  {
    if (offset > Size)
      throw new ArgumentOutOfRangeException(nameof(offset), offset, $"The range starts past the end of the blob, at byte {Size}.");
    if (length == 0)
      return default;
    if (offset == 0 && !(length < Size))
      return MapAll();
    var count = Math.Min(length ?? long.MaxValue, Size - offset);
    var first = Find(offset);
    var piece = Math.Min((offset - Runs[first].PlainStart) / PieceSize, Runs[first].LastPiece);
    var start = Runs[first].Start + piece * StoredPieceSize;
    var end = storedSize;
    if (offset + count < Size)
    {
      var last = Runs[Find(offset + count - 1)];
      end = last.Start + Math.Min(((offset + count - 1 - last.PlainStart) / PieceSize + 1) * StoredPieceSize, last.StoredSize);
    }
    return new(start, end - start, first, piece, (int)(offset - Runs[first].PlainStart - piece * PieceSize), count);
  }

  /// <summary>The encrypted range of all of the blob.</summary>
  internal EncryptedRange MapAll() => new(0, storedSize, 0, 0, 0, Size);

  /// <summary>The run that has a byte. The end of the contents is in the last run.</summary>
  int Find(long offset)
  {
    var (low, high) = (0, Runs.Count - 1);
    while (low < high)
    {
      var middle = (low + high) / 2;
      if (offset < Runs[middle].PlainStart + Runs[middle].Size)
        high = middle;
      else
        low = middle + 1;
    }
    return low;
  }
}
