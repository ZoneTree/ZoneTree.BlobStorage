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
    if (type == typeof(bool)) return bool.TryParse(text, out var on) ? on : throw new FormatException("Expected true or false.");
    if (type == typeof(double)) return Fraction(text);
    if (type == typeof(long)) return ParseSize(text);
    if (type == typeof(int)) return ConfigJson.IsSize(property.Name) ? checked((int)ParseSize(text)) : SettingReader.Whole(text);
    if (type == typeof(CompressionMethod)) return Named<CompressionMethod>(text);
    if (type == typeof(DiskSegmentMode)) return Named<DiskSegmentMode>(text);
    throw new InvalidOperationException($"Unknown setting {property.Name}.");
  }

  static double Fraction(string text) =>
      double.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : throw new FormatException("Expected a number.");

  static T Named<T>(string text) where T : struct, Enum =>
      Enum.GetNames<T>().Contains(text, StringComparer.OrdinalIgnoreCase) ? Enum.Parse<T>(text, true)
          : throw new FormatException($"Choose one of {string.Join(", ", Enum.GetNames<T>())}.");

  /// <summary>Applies the settings on top of the ones there are, and checks the result.</summary>
  internal static BlobStorageOptions StorageSettings(BlobStorageOptions current, SettingReader settings)
  {
    var problems = settings.Problems;
    if (current is not { DiskSegmentOptions: not null, MaintainerOptions: not null, WriteAheadLogOptions: not null })
    {
      problems.Add("Storage and its DiskSegmentOptions, MaintainerOptions and WriteAheadLogOptions cannot be null. Omit them for their defaults.");
      return current;
    }
    settings = settings.Under("storage-");
    var options = new BlobStorageOptions
    {
      Synchronous = settings.Read("synchronous", current.Synchronous, Named<SynchronousMode>),
      VolumeSize = settings.Read("volume-size", current.VolumeSize, ParseSize),
      InlineSize = settings.Read("inline-size", current.InlineSize, static text => checked((int)ParseSize(text))),
      CompactionThreshold = settings.Read("compaction-threshold", current.CompactionThreshold, Fraction),
      CompactionInterval = settings.Read("compaction-interval", current.CompactionInterval, Time),
      DownloadLease = settings.Read("download-lease", current.DownloadLease, Time),
      StageLifetime = settings.Read("stage-lifetime", current.StageLifetime, Time),
      StageSweepInterval = settings.Read("stage-sweep-interval", current.StageSweepInterval, Time),
      MutableSegmentMaxItemCount = settings.Number("mutable-segment-max-item-count", current.MutableSegmentMaxItemCount),
      DiskSegmentMaxItemCount = settings.Number("disk-segment-max-item-count", current.DiskSegmentMaxItemCount),
      DiskSegmentOptions = BlobStorageOptions.CopyOf(current.DiskSegmentOptions),
      MaintainerOptions = current.MaintainerOptions.Clone(),
      WriteAheadLogOptions = current.WriteAheadLogOptions.Clone()
    };
    foreach (var (flag, group, property) in EngineSettings(options))
      if (settings.Read(flag, null, text => ParseEngineValue(property, text)) is { } value)
        property.Set(group, value);
    problems.Check(options.Checks());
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
