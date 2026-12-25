namespace ZoneTree.BlobStorage.Server;

/// <summary>Storage and background maintenance settings shared by all containers.</summary>
public sealed class BlobStorageOptions
{
  /// <summary>The smallest volume size.</summary>
  public const long MinimumVolumeSize = 8L * 1024 * 1024;

  /// <summary>The largest blob stored with its properties.</summary>
  public const int MaximumInlineSize = 64 * 1024;

  /// <summary>Target size in bytes of each volume. Defaults to 1 GiB.</summary>
  public long VolumeSize { get; init; } = 1024L * 1024 * 1024;

  /// <summary>
  /// The largest blob stored with its properties, read and written with them in one step, up to
  /// <see cref="MaximumInlineSize"/>; zero stores every blob in volumes.
  /// </summary>
  public int InlineSize { get; init; } = 4096;

  /// <summary>Minimum unused fraction of a sealed volume before compaction, from 0.05 to 1.</summary>
  public double CompactionThreshold { get; init; } = 0.5;

  /// <summary>Delay between checks for reclaimable volumes and orphan parts.</summary>
  public TimeSpan CompactionInterval { get; init; } = TimeSpan.FromMinutes(1);

  /// <summary>Time a download protects its volumes and parts without renewal.</summary>
  public TimeSpan DownloadLease { get; init; } = TimeSpan.FromMinutes(1);

  /// <summary>How long a staged blob is retained before it becomes eligible for cleanup.</summary>
  public TimeSpan StageLifetime { get; init; } = TimeSpan.FromDays(1);

  /// <summary>Delay between scans for expired staged blobs.</summary>
  public TimeSpan StageSweepInterval { get; init; } = TimeSpan.FromHours(1);

  /// <summary>Checks the settings.</summary>
  /// <exception cref="ArgumentOutOfRangeException">A setting is out of its range.</exception>
  internal void Validate()
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(VolumeSize, MinimumVolumeSize, nameof(VolumeSize));
    ArgumentOutOfRangeException.ThrowIfNegative(InlineSize, nameof(InlineSize));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(InlineSize, MaximumInlineSize, nameof(InlineSize));
    if (!(CompactionThreshold >= 0.05 && CompactionThreshold <= 1))
      throw new ArgumentOutOfRangeException(nameof(CompactionThreshold), CompactionThreshold, "The compaction threshold is from 0.05 to 1.");
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(CompactionInterval, TimeSpan.Zero, nameof(CompactionInterval));
    ArgumentOutOfRangeException.ThrowIfLessThan(DownloadLease, TimeSpan.FromSeconds(1), nameof(DownloadLease));
    ArgumentOutOfRangeException.ThrowIfLessThan(StageLifetime, TimeSpan.FromSeconds(1), nameof(StageLifetime));
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StageSweepInterval, TimeSpan.Zero, nameof(StageSweepInterval));
  }
}
