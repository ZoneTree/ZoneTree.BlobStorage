using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ZoneTree.Options;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal partial class ConfigJson
{
  // Use the source-generated metadata for both reading and writing the configuration.
  // A partial DiskSegmentOptions object must keep the SQL sparse step of 64.
  internal static JsonTypeInfo<DaemonConfig> FileModel => FileOptions.Model;

  static class FileOptions
  {
    internal static readonly JsonTypeInfo<DaemonConfig> Model = CreateFileModel();
  }

  static JsonTypeInfo<DaemonConfig> CreateFileModel()
  {
    var options = new JsonSerializerOptions(Default.Options)
    {
      TypeInfoResolver = Default.WithAddedModifier(info =>
      {
        if (info.Type == typeof(DiskSegmentOptions))
          info.CreateObject = Server.BlobStorageOptions.DefaultDiskOptions;
        if (info.Type == typeof(BlobStorageOptions) || info.Type == typeof(DiskSegmentOptions) ||
            info.Type == typeof(BlobWriteAheadLogOptions) || info.Type == typeof(BackupConfig))
          foreach (var property in info.Properties)
            if (IsSize(property.Name))
              property.CustomConverter = property.PropertyType == typeof(int) ? new ByteSize<int>() : new ByteSize<long>();
      })
    };
    options.Converters.Add(new JsonStringEnumConverter<SynchronousMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    options.Converters.Add(new JsonStringEnumConverter<DiskSegmentMode>(allowIntegerValues: false));
    options.Converters.Add(new JsonStringEnumConverter<CompressionMethod>(allowIntegerValues: false));
    options.MakeReadOnly();
    return (JsonTypeInfo<DaemonConfig>)options.GetTypeInfo(typeof(DaemonConfig));
  }

  internal static bool IsSize(string property) => property is "VolumeSize" or "InlineSize" or "CompressionBlockSize" or "MaximumChunkSize" or "MaximumBytesPerSecond";

  sealed class ByteSize<T> : JsonConverter<T> where T : System.Numerics.IBinaryInteger<T>
  {
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
      try { return T.CreateChecked(reader.TokenType == JsonTokenType.String ? Cli.ParseSize(reader.GetString()) : reader.GetInt64()); }
      catch (Exception error) when (error is FormatException or OverflowException or InvalidOperationException)
      {
        throw new JsonException("Expected a size in bytes or a value such as 4MiB.", error);
      }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteNumberValue(long.CreateChecked(value));
  }
}

internal static partial class Cli
{
  static readonly string[] StorageFlags = ["synchronous", "volume-size", "inline-size", "compaction-threshold", "compaction-interval",
      "download-lease", "stage-lifetime", "stage-sweep-interval", "mutable-segment-max-item-count", "disk-segment-max-item-count"];

  // One list of source-generated settings drives flag parsing, environment overrides and help.
  internal static IEnumerable<(string Flag, object Group, JsonPropertyInfo Property)> EngineSettings(BlobStorageOptions storage)
  {
    foreach (var group in ConfigJson.Default.BlobStorageOptions.Properties)
    {
      if (group.Name is not ("DiskSegmentOptions" or "MaintainerOptions" or "WriteAheadLogOptions"))
        continue;
      var instance = group.Get(storage) ?? throw new ArgumentException($"Storage.{group.Name} requires an object.");
      foreach (var property in ConfigJson.Default.GetTypeInfo(group.PropertyType).Properties)
      {
        var flag = JsonNamingPolicy.KebabCaseLower.ConvertName(group.Name) + "-" + JsonNamingPolicy.KebabCaseLower.ConvertName(property.Name);
        yield return (flag, instance, property);
      }
    }
  }

  static object ParseEngineValue(JsonPropertyInfo property, string text)
  {
    var type = property.PropertyType;
    if (type == typeof(TimeSpan)) return Time(text);
    if (type == typeof(bool)) return bool.Parse(text);
    if (type == typeof(double)) return double.Parse(text, CultureInfo.InvariantCulture);
    if (type == typeof(long)) return ParseSize(text);
    if (type == typeof(int)) return ConfigJson.IsSize(property.Name) ? checked((int)ParseSize(text)) : int.Parse(text, CultureInfo.InvariantCulture);
    if (type == typeof(CompressionMethod)) return Named<CompressionMethod>(text);
    if (type == typeof(DiskSegmentMode)) return Named<DiskSegmentMode>(text);
    throw new InvalidOperationException($"Unknown setting {property.Name}.");
  }

  static T Named<T>(string text) where T : struct, Enum =>
      Enum.GetNames<T>().Contains(text, StringComparer.OrdinalIgnoreCase) ? Enum.Parse<T>(text, true)
          : throw new FormatException($"Choose one of {string.Join(", ", Enum.GetNames<T>())}.");

  internal static BlobStorageOptions StorageSettings(BlobStorageOptions current, Func<string, string> setting)
  {
    ArgumentNullException.ThrowIfNull(current);
    long Size(string name, long fallback) => setting("storage-" + name) is { } value ? ParseSize(value) : fallback;
    int Count(string name, int fallback) => setting("storage-" + name) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
    TimeSpan Duration(string name, TimeSpan fallback) => setting("storage-" + name) is { } value ? Time(value) : fallback;
    var options = new BlobStorageOptions
    {
      Synchronous = setting("storage-synchronous") is { } sync ? Named<SynchronousMode>(sync) : current.Synchronous,
      VolumeSize = Size("volume-size", current.VolumeSize),
      InlineSize = checked((int)Size("inline-size", current.InlineSize)),
      CompactionThreshold = setting("storage-compaction-threshold") is { } threshold ?
          double.Parse(threshold, CultureInfo.InvariantCulture) : current.CompactionThreshold,
      CompactionInterval = Duration("compaction-interval", current.CompactionInterval),
      DownloadLease = Duration("download-lease", current.DownloadLease),
      StageLifetime = Duration("stage-lifetime", current.StageLifetime),
      StageSweepInterval = Duration("stage-sweep-interval", current.StageSweepInterval),
      MutableSegmentMaxItemCount = Count("mutable-segment-max-item-count", current.MutableSegmentMaxItemCount),
      DiskSegmentMaxItemCount = Count("disk-segment-max-item-count", current.DiskSegmentMaxItemCount),
      DiskSegmentOptions = BlobStorageOptions.CopyOf(current.DiskSegmentOptions),
      MaintainerOptions = current.MaintainerOptions?.Clone(),
      WriteAheadLogOptions = current.WriteAheadLogOptions?.Clone()
    };
    foreach (var (flag, group, property) in EngineSettings(options))
      if (setting("storage-" + flag) is { } value)
      {
        try { property.Set(group, ParseEngineValue(property, value)); }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
          throw new ArgumentException($"--storage-{flag} received '{value}'. {error.Message}", error);
        }
      }
    options.Validate();
    return options;
  }

  /// <summary>A time as ztblobd.json writes one, "hh:mm:ss" with optional days and fractions: 00:00:10.</summary>
  internal static TimeSpan Time(string value) =>
      TimeSpan.TryParseExact(value.Trim(), "c", CultureInfo.InvariantCulture, out var time)
          ? time
          : throw new FormatException($"'{value}' is not a time such as 00:00:10.");

  internal static long ParseSize(string value)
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
