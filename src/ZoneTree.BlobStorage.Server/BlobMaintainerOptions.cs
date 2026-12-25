namespace ZoneTree.BlobStorage.Server;

/// <summary>Background merges and cache cleanup for the shared metadata tree.</summary>
public sealed class BlobMaintainerOptions
{
  /// <summary>
  /// The record count in read-only segments that, once exceeded, starts a merge when the mutable segment moves
  /// forward. ZoneTree's default, 0, merges at every move.
  /// </summary>
  public int MergeThreshold { get; set; }

  /// <summary>
  /// The read-only segment count that, once exceeded, starts a merge when the mutable segment moves forward,
  /// whatever <see cref="MergeThreshold"/> is. ZoneTree's default is 64.
  /// </summary>
  public int MaximumReadOnlySegmentCount { get; set; } = 64;

  /// <summary>
  /// Minimum number of eligible bottom segments for a size-tiered merge. Values below 2 disable these merges.
  /// </summary>
  public int MinimumBottomSegmentsToMerge { get; set; } = 4;

  /// <summary>
  /// Include an older segment if its record count is at most this multiple of the combined newer segments.
  /// </summary>
  public double BottomSegmentsSizeRatio { get; set; } = 2;

  /// <summary>
  /// Releases, every <see cref="InactiveBlockCacheCleanupInterval"/>, the disk blocks unread for
  /// <see cref="BlockCacheLifetime"/> and the cached records past their lifetimes
  /// (<c>DiskSegmentOptions.KeyCacheRecordLifetime</c>, <c>ValueCacheRecordLifetime</c>). On by default.
  /// </summary>
  public bool EnableInactiveCacheCleanup { get; set; } = true;

  /// <summary>How long an unread disk block stays cached. ZoneTree's default is 1 minute.</summary>
  public TimeSpan BlockCacheLifetime { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>How often the inactive caches are cleaned. ZoneTree's default is 30 seconds.</summary>
  public TimeSpan InactiveBlockCacheCleanupInterval { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>Periodically moves the mutable segment to disk to limit WAL replay at startup.</summary>
  public bool EnablePeriodicCompaction { get; set; } = true;

  /// <summary>The time between periodic compactions. ZoneTree's default is 60 minutes.</summary>
  public TimeSpan PeriodicCompactionInterval { get; set; } = TimeSpan.FromMinutes(60);

  /// <summary>
  /// Validate timer intervals before background jobs start so failures reach the caller.
  /// </summary>
  internal void Validate()
  {
    static void Positive(TimeSpan value, string name)
    {
      if (value < TimeSpan.FromMilliseconds(1) || value.TotalMilliseconds > int.MaxValue)
        throw new ArgumentOutOfRangeException(name, value, $"MaintainerOptions.{name} is from 1 to int.MaxValue milliseconds.");
    }
    static void NotNegative(double value, string name)
    {
      if (!(value >= 0))
        throw new ArgumentOutOfRangeException(name, value, $"MaintainerOptions.{name} cannot be negative.");
    }
    NotNegative(MergeThreshold, nameof(MergeThreshold));
    NotNegative(MaximumReadOnlySegmentCount, nameof(MaximumReadOnlySegmentCount));
    NotNegative(MinimumBottomSegmentsToMerge, nameof(MinimumBottomSegmentsToMerge));
    if (!(BottomSegmentsSizeRatio > 0) || double.IsInfinity(BottomSegmentsSizeRatio))
      throw new ArgumentOutOfRangeException(nameof(BottomSegmentsSizeRatio), BottomSegmentsSizeRatio,
          "MaintainerOptions.BottomSegmentsSizeRatio is a positive number.");
    if (BlockCacheLifetime < TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(BlockCacheLifetime), BlockCacheLifetime,
          "MaintainerOptions.BlockCacheLifetime cannot be negative.");
    if (EnableInactiveCacheCleanup)
      Positive(InactiveBlockCacheCleanupInterval, nameof(InactiveBlockCacheCleanupInterval));
    if (EnablePeriodicCompaction)
      Positive(PeriodicCompactionInterval, nameof(PeriodicCompactionInterval));
  }

  internal BlobMaintainerOptions Clone() => (BlobMaintainerOptions)MemberwiseClone();

  internal void Apply(IMaintainer maintainer)
  {
    maintainer.MergeThreshold = MergeThreshold;
    maintainer.MaximumReadOnlySegmentCount = MaximumReadOnlySegmentCount;
    maintainer.MinimumBottomSegmentsToMerge = MinimumBottomSegmentsToMerge;
    maintainer.BottomSegmentsSizeRatio = BottomSegmentsSizeRatio;
    maintainer.BlockCacheLifetime = BlockCacheLifetime;
    if (maintainer.InactiveBlockCacheCleanupInterval != InactiveBlockCacheCleanupInterval)
    {
      maintainer.InactiveBlockCacheCleanupInterval = InactiveBlockCacheCleanupInterval;
      maintainer.EnableInactiveCacheCleanup = false;
    }
    maintainer.EnableInactiveCacheCleanup = EnableInactiveCacheCleanup;
    maintainer.PeriodicCompactionInterval = PeriodicCompactionInterval;
    maintainer.EnablePeriodicCompaction = EnablePeriodicCompaction;
  }
}
