using ZoneTree.Options;

namespace ZoneTree.BlobStorage.Server;

/// <summary>When blob writes wait for the shared write-ahead log to reach disk.</summary>
public enum SynchronousMode : byte
{
  /// <summary>Append before replying and sync in the background. Power loss can undo recent writes.</summary>
  Normal,
  /// <summary>Wait for the log to reach disk before replying to each write.</summary>
  Full
}

/// <summary>Storage and background maintenance settings shared by all containers.</summary>
public sealed class BlobStorageOptions
{
  /// <summary>The smallest volume size.</summary>
  public const long MinimumVolumeSize = 8L * 1024 * 1024;

  /// <summary>The largest blob stored with its properties.</summary>
  public const int MaximumInlineSize = 64 * 1024;

  /// <summary>Defaults to <see cref="SynchronousMode.Normal"/>. Small extents can use the shared WAL until their volume flush completes.</summary>
  public SynchronousMode Synchronous { get; init; } = SynchronousMode.Normal;

  /// <summary>Target size in bytes of each volume. Defaults to 1 GiB.</summary>
  public long VolumeSize { get; init; } = 1024L * 1024 * 1024;

  /// <summary>
  /// The largest blob stored with its properties, read and written with them in one step, up to
  /// <see cref="MaximumInlineSize"/>; zero stores every blob in volumes.
  /// </summary>
  public int InlineSize { get; init; } = 4096;

  /// <summary>Minimum unused fraction of a sealed volume before automatic compaction, from 0.05 to 1.</summary>
  public double CompactionThreshold { get; init; } = 0.5;

  /// <summary>Delay between checks for reclaimable volumes and orphan parts.</summary>
  public TimeSpan CompactionInterval { get; init; } = TimeSpan.FromMinutes(1);

  /// <summary>Time a download protects its volumes and parts without renewal.</summary>
  public TimeSpan DownloadLease { get; init; } = TimeSpan.FromMinutes(1);

  /// <summary>How long a staged blob is retained before it becomes eligible for cleanup.</summary>
  public TimeSpan StageLifetime { get; init; } = TimeSpan.FromDays(1);

  /// <summary>
  /// Delay between scans for expired staged blobs, and for the earlier versions and idle uploads that the retention
  /// rules of their containers let go.
  /// </summary>
  public TimeSpan StageSweepInterval { get; init; } = TimeSpan.FromHours(1);

  /// <summary>Number of metadata records before the mutable segment rolls over.</summary>
  public int MutableSegmentMaxItemCount { get; init; } = DefaultValues.MutableSegmentMaxItemCount;

  /// <summary>Record count above which a disk segment becomes a bottom segment.</summary>
  public int DiskSegmentMaxItemCount { get; init; } = DefaultValues.DiskSegmentMaxItemCount;

  /// <summary>Metadata compression, layout, sparse sampling and caches.</summary>
  public DiskSegmentOptions DiskSegmentOptions { get; init; } = DefaultDiskOptions();

  /// <summary>Merge policy, cache cleanup and periodic metadata compaction.</summary>
  public BlobMaintainerOptions MaintainerOptions { get; init; } = new();

  /// <summary>Compression and chunk sizing for the ordered shared journal.</summary>
  public BlobWriteAheadLogOptions WriteAheadLogOptions { get; init; } = new();

  internal static DiskSegmentOptions DefaultDiskOptions() => new() { DefaultSparseArrayStepSize = 64 };

  internal static DiskSegmentOptions CopyOf(DiskSegmentOptions options) => options == null ? null : new()
  {
    Mode = options.Mode,
    CompressionBlockSize = options.CompressionBlockSize,
    CompressionMethod = options.CompressionMethod,
    CompressionLevel = options.CompressionLevel,
    MaximumRecordCount = options.MaximumRecordCount,
    MinimumRecordCount = options.MinimumRecordCount,
    KeyCacheSize = options.KeyCacheSize,
    ValueCacheSize = options.ValueCacheSize,
    MaterializedEntryCacheSize = options.MaterializedEntryCacheSize,
    SearchHintPrefetchSize = options.SearchHintPrefetchSize,
    KeyCacheRecordLifetime = options.KeyCacheRecordLifetime,
    ValueCacheRecordLifetime = options.ValueCacheRecordLifetime,
    DefaultSparseArrayStepSize = options.DefaultSparseArrayStepSize,
  };

  /// <summary>Checks the settings.</summary>
  /// <exception cref="ArgumentOutOfRangeException">A setting is out of its range.</exception>
  internal void Validate()
  {
    foreach (var check in Checks())
      check();
  }

  /// <summary>One check for each rule, which throws if the options break it.</summary>
  internal IEnumerable<Action> Checks()
  {
    yield return () =>
    {
      if (!Enum.IsDefined(Synchronous))
        throw new ArgumentOutOfRangeException(nameof(Synchronous));
    };
    yield return () => ArgumentOutOfRangeException.ThrowIfLessThan(VolumeSize, MinimumVolumeSize, nameof(VolumeSize));
    yield return () => ArgumentOutOfRangeException.ThrowIfNegative(InlineSize, nameof(InlineSize));
    yield return () => ArgumentOutOfRangeException.ThrowIfGreaterThan(InlineSize, MaximumInlineSize, nameof(InlineSize));
    yield return () =>
    {
      if (!(CompactionThreshold >= 0.05 && CompactionThreshold <= 1))
        throw new ArgumentOutOfRangeException(nameof(CompactionThreshold), CompactionThreshold, "The compaction threshold is from 0.05 to 1.");
    };
    yield return () => ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(CompactionInterval, TimeSpan.Zero, nameof(CompactionInterval));
    yield return () => ArgumentOutOfRangeException.ThrowIfLessThan(DownloadLease, TimeSpan.FromSeconds(1), nameof(DownloadLease));
    yield return () => ArgumentOutOfRangeException.ThrowIfLessThan(StageLifetime, TimeSpan.FromSeconds(1), nameof(StageLifetime));
    yield return () => ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StageSweepInterval, TimeSpan.Zero, nameof(StageSweepInterval));
    yield return () => ArgumentNullException.ThrowIfNull(DiskSegmentOptions);
    yield return () => ArgumentNullException.ThrowIfNull(MaintainerOptions);
    yield return () => ArgumentNullException.ThrowIfNull(WriteAheadLogOptions);
    if (DiskSegmentOptions == null || MaintainerOptions == null || WriteAheadLogOptions == null)
      yield break;
    foreach (var check in MaintainerOptions.Checks())
      yield return check;
    yield return ValidateEngine;
  }

  void ValidateEngine()
  {
    try { BlobMetadata.Factory(null, this).Validate(); }
    catch (Exceptions.InvalidOptionValueException error)
    {
      throw new ArgumentException($"Storage.{error.Option} has invalid value {error.Value}. {error.Rule}.", error);
    }
    catch (Exceptions.ZoneTreeException error)
    {
      throw new ArgumentException($"Storage configuration. {error.Message}", error);
    }
  }
}

/// <summary>Settings for the shared write-ahead log.</summary>
public sealed class BlobWriteAheadLogOptions
{
  /// <summary>Journal block compression. Defaults to uncompressed as in ZoneTree.Sql.</summary>
  public CompressionMethod CompressionMethod { get; set; } = CompressionMethod.None;
  /// <summary>Zstd compression level when compression is enabled.</summary>
  public int CompressionLevel { get; set; } = WriteAheadLogDefaultValues.CompressionLevel;
  /// <summary>Journal block size in bytes.</summary>
  public int CompressionBlockSize { get; set; } = WriteAheadLogDefaultValues.CompressionBlockSize;
  /// <summary>Target uncompressed size in bytes of each journal chunk.</summary>
  public long MaximumChunkSize { get; set; } = new WAL.SharedModeOptions().MaximumChunkSize;

  internal BlobWriteAheadLogOptions Clone() => (BlobWriteAheadLogOptions)MemberwiseClone();
}
