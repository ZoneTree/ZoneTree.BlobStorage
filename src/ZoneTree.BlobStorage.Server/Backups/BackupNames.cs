using System.Globalization;

namespace ZoneTree.BlobStorage.Server;

/// <summary>A range of a volume's bytes, which one object of a backup location holds.</summary>
internal readonly record struct VolumePiece(long Start, long End)
{
  internal long Length => End - Start;
}

/// <summary>
/// The names of the objects at a backup location, which all backups there share:
/// <code>
/// owner                                              the storage that backs up here
/// points/NAME                                        a completed backup: what it consists of
/// records/HH/SHA256                                  a chunk of metadata records, named by its content
/// volumes/CONTAINER/NUMBER-IDENTITY/START-END        a range of a volume
/// </code>
/// Only names of exactly these forms are ever deleted, so a mistaken location loses nothing.
/// </summary>
internal static class BackupNames
{
  internal const string Owner = "owner";
  internal const string Points = "points/";
  internal const string Records = "records/";
  internal const string Volumes = "volumes/";
  const string TimeFormat = "yyyyMMdd'T'HHmmss.fff'Z'";
  const int HashLength = 64;

  /// <summary>The name of a backup without a name of its own.</summary>
  internal static string Automatic(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

  internal static bool TryParseAutomatic(string name, out DateTimeOffset time)
      => DateTimeOffset.TryParseExact(name, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);

  internal static bool IsPoint(string name) => !string.IsNullOrEmpty(name) && name.Length <= 128 && char.IsAsciiLetterOrDigit(name[0]) &&
      name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

  internal static void ValidatePoint(string name)
  {
    if (!IsPoint(name))
      throw new ArgumentException("A backup name has up to 128 ASCII letters, digits, '-', '_' and '.', and starts with a letter or a digit.", nameof(name));
  }

  /// <summary>Checks the name that a new backup is to have for good.</summary>
  internal static void ValidateNew(string name)
  {
    ValidatePoint(name);
    if (TryParseAutomatic(name, out _))
      throw new ArgumentException("Backups without a name of their own are named like this. Choose another name.");
    if (OperatingSystem.IsWindows() && LocalFiles.IsReservedOnWindows(name))
      throw new ArgumentException("Windows cannot use this name for a file. Choose another name.");
  }

  internal static string Point(string name) => Points + name;

  internal static string Chunk(ReadOnlySpan<byte> hash)
  {
    var text = Convert.ToHexStringLower(hash);
    return $"{Records}{text[..2]}/{text}";
  }

  static bool IsChunk(string name)
  {
    var text = name.AsSpan(Records.Length);
    return text.Length == 3 + HashLength && text[2] == '/' && text[..2].SequenceEqual(text.Slice(3, 2)) &&
        !text[3..].ContainsAnyExcept("0123456789abcdef");
  }

  internal static string Volume(long container, long number, ulong identity)
      => string.Create(CultureInfo.InvariantCulture, $"{Volumes}{container}/{number}-{identity:x16}/");

  internal static string Piece(SnapshotVolume volume, VolumePiece piece)
      => Piece(Volume(volume.Container, volume.Number, volume.Identity), piece);

  internal static string Piece(string volume, VolumePiece piece) => string.Create(CultureInfo.InvariantCulture, $"{volume}{piece.Start}-{piece.End}");

  /// <summary>Splits a piece's name into that of its volume and its range.</summary>
  internal static bool TryParsePiece(string name, out string volume, out VolumePiece piece)
  {
    (volume, piece) = (null, default);
    var parts = name.Split('/');
    if (parts.Length != 4 || !name.StartsWith(Volumes, StringComparison.Ordinal))
      return false;
    var numbers = parts[2].Split('-');
    var range = parts[3].Split('-');
    if (numbers.Length != 2 || range.Length != 2 || !TryNumber(parts[1], out var container) || !TryNumber(numbers[0], out var number) ||
        !ulong.TryParse(numbers[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var identity) ||
        !TryNumber(range[0], out var start) || !TryNumber(range[1], out var end) || end <= start)
      return false;
    (volume, piece) = (Volume(container, number, identity), new(start, end));
    return Piece(volume, piece) == name;
  }

  static bool TryNumber(string text, out long value) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

  /// <summary>Whether an object is part of the content of backups, which goes once no backup needs it.</summary>
  internal static bool IsContent(string name) => name.StartsWith(Records, StringComparison.Ordinal) && IsChunk(name) || TryParsePiece(name, out _, out _);
}
