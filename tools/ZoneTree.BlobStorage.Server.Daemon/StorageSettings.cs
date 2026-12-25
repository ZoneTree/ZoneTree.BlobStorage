using System.Globalization;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  static readonly string[] StorageFlags = ["volume-size", "inline-size", "compaction-threshold", "compaction-interval",
      "download-lease", "stage-lifetime", "stage-sweep-interval"];

  static BlobStorageOptions StorageSettings(BlobStorageOptions current, Func<string, string> setting)
  {
    ArgumentNullException.ThrowIfNull(current);
    long Size(string name, long fallback) => setting("storage-" + name) is { } value ? ParseSize(value) : fallback;
    TimeSpan Duration(string name, TimeSpan fallback) => setting("storage-" + name) is { } value ? Time(value) : fallback;
    var options = new BlobStorageOptions
    {
      VolumeSize = Size("volume-size", current.VolumeSize),
      InlineSize = checked((int)Size("inline-size", current.InlineSize)),
      CompactionThreshold = setting("storage-compaction-threshold") is { } threshold ?
          double.Parse(threshold, CultureInfo.InvariantCulture) : current.CompactionThreshold,
      CompactionInterval = Duration("compaction-interval", current.CompactionInterval),
      DownloadLease = Duration("download-lease", current.DownloadLease),
      StageLifetime = Duration("stage-lifetime", current.StageLifetime),
      StageSweepInterval = Duration("stage-sweep-interval", current.StageSweepInterval)
    };
    options.Validate();
    return options;
  }

  /// <summary>A time as ztblobd.json writes one, "hh:mm:ss" with optional days and fractions: 00:00:10.</summary>
  static TimeSpan Time(string value) =>
      TimeSpan.TryParseExact(value.Trim(), "c", CultureInfo.InvariantCulture, out var time)
          ? time
          : throw new FormatException($"'{value}' is not a time such as 00:00:10.");

  static long ParseSize(string value)
  {
    var text = value.Trim();
    var digits = 0;
    while (digits < text.Length && char.IsAsciiDigit(text[digits]))
      ++digits;
    var unit = text[digits..].Trim().ToUpperInvariant();
    long scale = unit switch
    {
      "" or "B" => 1,
      "K" or "KB" or "KIB" => 1L << 10,
      "M" or "MB" or "MIB" => 1L << 20,
      "G" or "GB" or "GIB" => 1L << 30,
      _ => 0,
    };
    if (digits == 0 || scale == 0 || !long.TryParse(text.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        || number > long.MaxValue / scale)
    {
      throw new FormatException($"'{value}' is not a size in bytes, such as 67108864 or 64MiB.");
    }
    return number * scale;
  }
}
