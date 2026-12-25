using System.Globalization;
using ZoneTree.Composite;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The keys of a container's records column, composite keys that each start with the kind of what they hold, so a
/// blob's name never meets a key of the container's own: <c>b</c> and a blob's name, <c>o</c> and an earlier version
/// of a blob, <c>p</c> and an upload's id and a part's number, <c>s</c> and a staged blob's id, <c>u</c> and
/// an upload's id, <c>v</c> and a volume's number, and <c>x</c> and the number of an intent, a change of several keys
/// that has not finished. Blobs come first, in the order of their names.
/// </summary>
/// <remarks>
/// A blob's record is under its key: <c>b</c> and its name, or <c>s</c> and its id. The extents of its bytes name
/// the key they were written for, so a walk over a volume finds the record that uses each extent. An earlier version
/// is under <c>o</c>, its blob's name, the time it stopped being current, descending so the newest comes first, and
/// its write's id, so every version of a name sorts together and the names keep their order.
/// </remarks>
internal static class BlobKeys
{
  internal const char Blob = 'b';
  internal const char Version = 'o';
  internal const char Part = 'p';
  internal const char Stage = 's';
  internal const char Upload = 'u';
  internal const char Volume = 'v';
  internal const char Intent = 'x';

  static readonly CompositeKeyLayout<string> Blobs = new(CompositeKey.Create(Blob));
  static readonly CompositeKeyLayout<string, long, Guid> Versions = new(
      CompositeKey.Create(Version), CompositeKeyOrder.Ascending, CompositeKeyOrder.Descending);
  static readonly CompositeKeyLayout<Guid, int> Parts = new(CompositeKey.Create(Part));
  static readonly CompositeKeyLayout<Guid> Stages = new(CompositeKey.Create(Stage));
  static readonly CompositeKeyLayout<Guid> Uploads = new(CompositeKey.Create(Upload));
  static readonly CompositeKeyLayout<long> Volumes = new(CompositeKey.Create(Volume));
  static readonly CompositeKeyLayout<long> Intents = new(CompositeKey.Create(Intent));

  /// <summary>The kind of what a key holds, its first element.</summary>
  internal static char KindOf(ReadOnlySpan<byte> key) => CompositeKey.Get<char>(key, 0);

  internal static byte[] OfBlob(string name) => Blobs.Create(name);

  /// <summary>The name of a blob's key.</summary>
  internal static string NameOf(ReadOnlySpan<byte> key) => Blobs.Decode(key);

  /// <summary>The text a blob's key names it by: a named blob's name, or a staged blob's id.</summary>
  internal static string TextOf(ReadOnlySpan<byte> key)
      => KindOf(key) == Stage ? UploadId(ParseStage(key)) : NameOf(key);

  /// <summary>The keys of the blobs whose names start with a prefix, every blob's for an empty one.</summary>
  internal static CompositeKeyRange BlobsUnder(string prefix) => Blobs.BeginsWith(prefix);

  internal static string UploadId(Guid writeId) => writeId.ToString("N");

  /// <summary>Reads an upload's id; false for text that is not one.</summary>
  internal static bool TryParseUpload(string id, out Guid writeId)
      => Guid.TryParseExact(id ?? string.Empty, "N", out writeId);

  internal static byte[] OfUpload(Guid writeId) => Uploads.Create(writeId);

  /// <summary>The keys of every upload.</summary>
  internal static readonly CompositeKeyRange EveryUpload = Uploads.Range();

  /// <summary>The key of a part of an upload, or of a blob an upload completed, which keeps its parts' extents.</summary>
  internal static byte[] OfPart(Guid writeId, int number) => Parts.Create(writeId, number);

  /// <summary>The keys of every part of an upload.</summary>
  internal static CompositeKeyRange PartsOf(Guid writeId) => Parts.Range(writeId);

  /// <summary>The keys of every part of every upload.</summary>
  internal static readonly CompositeKeyRange EveryPart = Parts.Range();

  internal static (Guid WriteId, int Number) ParsePart(ReadOnlySpan<byte> key) => Parts.Decode(key);

  internal static Guid ParseUpload(ReadOnlySpan<byte> key) => Uploads.Decode(key);

  /// <summary>The key of a staged blob, by its id: the id of the write that staged it.</summary>
  internal static byte[] OfStage(Guid id) => Stages.Create(id);

  internal static Guid ParseStage(ReadOnlySpan<byte> key) => Stages.Decode(key);

  /// <summary>The keys of every staged blob.</summary>
  internal static readonly CompositeKeyRange EveryStage = Stages.Range();

  /// <summary>Reads a staged blob's id from a reference's; false for text that is not one.</summary>
  internal static bool TryParseStage(string id, out Guid stage)
  {
    // The id is the write's in lowercase, as the stage gave it, so each blob has one reference.
    if (id is { Length: 32 } && Guid.TryParseExact(id, "N", out stage) && id == UploadId(stage))
      return true;
    stage = default;
    return false;
  }

  internal static byte[] OfVolume(long number) => Volumes.Create(number);

  internal static long ParseVolume(ReadOnlySpan<byte> key) => Volumes.Decode(key);

  /// <summary>The keys of every volume.</summary>
  internal static readonly CompositeKeyRange EveryVolume = Volumes.Range();

  internal static byte[] OfIntent(long number) => Intents.Create(number);

  internal static long ParseIntent(ReadOnlySpan<byte> key) => Intents.Decode(key);

  /// <summary>The keys of every intent, in the order they were written.</summary>
  internal static readonly CompositeKeyRange EveryIntent = Intents.Range();

  /// <summary>Whether a key is a blob's: <c>b</c> and a name a blob may have, or <c>s</c> and a staged blob's id.</summary>
  internal static bool IsBlobKey(ReadOnlySpan<byte> key)
      => Blobs.TryDecode(key, out var name) && BlobNames.IsBlob(name) || Stages.TryDecode(key, out _);

  /// <summary>
  /// The text whose stripe's lock the writes of a blob's record take: its name for a blob with one, which every
  /// write of the name and of its earlier versions shares, its id's text after <c>s</c> for a staged blob, and how
  /// messages name it for any other.
  /// </summary>
  internal static string LockOf(ReadOnlySpan<byte> key)
  {
    if (Blobs.TryDecode(key, out var name))
      return name;
    if (Versions.TryDecode(key, out var version))
      return version.Item1;
    return Stages.TryDecode(key, out var stage) ? Stage + UploadId(stage) : Describe(key);
  }

  /// <summary>
  /// How messages name what a key holds: a blob, an earlier version of one, a staged blob, a part, an upload, a
  /// volume or an intent, and the key's elements for bytes that are none of them.
  /// </summary>
  internal static string Describe(ReadOnlySpan<byte> key)
  {
    if (Blobs.TryDecode(key, out var name))
      return $"blob '{name}'";
    if (Versions.TryDecode(key, out var version))
      return $"version '{UploadId(version.Item3)}' of blob '{version.Item1}'";
    if (Stages.TryDecode(key, out var stage))
      return $"staged blob '{UploadId(stage)}'";
    if (Parts.TryDecode(key, out var part))
      return string.Create(CultureInfo.InvariantCulture, $"part {part.Item2} of upload '{UploadId(part.Item1)}'");
    if (Uploads.TryDecode(key, out var upload))
      return $"upload '{UploadId(upload)}'";
    if (Volumes.TryDecode(key, out var volume))
      return string.Create(CultureInfo.InvariantCulture, $"volume {volume}");
    if (Intents.TryDecode(key, out var intent))
      return string.Create(CultureInfo.InvariantCulture, $"intent {intent}");
    return $"record {CompositeKey.Format(key)}";
  }

  /// <summary>The keys of the earlier versions of a blob, newest first.</summary>
  internal static CompositeKeyRange VersionsOf(string name) => Versions.Range(name);

  /// <summary>The keys of the earlier versions of the blobs whose names start with a prefix.</summary>
  internal static CompositeKeyRange VersionsUnder(string prefix) => Versions.BeginsWith(prefix);

  /// <summary>The key of an earlier version of a blob: its name, when it stopped being current, newest first, and its write.</summary>
  internal static byte[] OfVersion(string name, long archivedTicks, Guid writeId) => Versions.Create(name, archivedTicks, writeId);

  /// <summary>The name and write of an earlier version's key.</summary>
  /// <exception cref="ArgumentException">The key is not one of an earlier version.</exception>
  internal static (string Name, Guid WriteId) ParseVersion(ReadOnlySpan<byte> key)
  {
    var (name, _, writeId) = Versions.Decode(key);
    return (name, writeId);
  }

  /// <summary>Reads the name of an earlier version's key; false for bytes that are not one.</summary>
  internal static bool TryParseVersion(ReadOnlySpan<byte> key, out string name)
  {
    if (Versions.TryDecode(key, out var version))
    {
      name = version.Item1;
      return true;
    }
    name = null;
    return false;
  }

  /// <summary>
  /// Compares the names of two keys of named blobs or of their earlier versions as the keys sort them, by their
  /// encoded bytes, which sort as the names do.
  /// </summary>
  internal static int CompareNames(ReadOnlySpan<byte> key, ReadOnlySpan<byte> other)
      => CompositeKey.ElementBytes(key, 1).SequenceCompareTo(CompositeKey.ElementBytes(other, 1));
}
