namespace ZoneTree.BlobStorage.Server;

/// <summary>Where a server backs up to, how often, and which backups it keeps.</summary>
public sealed class BlobBackupOptions
{
  /// <summary>The slowest <see cref="MaximumBytesPerSecond"/>.</summary>
  public const long MinimumBytesPerSecond = 64 * 1024;

  /// <summary>A directory, or a container on another server. By default the directory <c>backups</c> in the data directory.</summary>
  public BlobBackupLocation Location { get; init; }

  /// <summary>
  /// Time from the start of a backup to the start of the next. By default backups are only created on request. A server
  /// that was down when a backup was due creates it once it starts. A failed backup is tried again within the hour.
  /// </summary>
  public TimeSpan? Interval { get; init; }

  /// <summary>Keeps this many of the newest backups. Without any of the three rules, every backup stays.</summary>
  /// <remarks>The rules apply after each backup, and only to backups without a name of their own. A backup stays while any rule keeps it.</remarks>
  public int? KeepLast { get; init; }

  /// <summary>Keeps the newest backup of each of this many days in UTC, not counting days without one.</summary>
  public int? KeepDaily { get; init; }

  /// <summary>Keeps the newest backup of each of this many ISO weeks in UTC, not counting weeks without one.</summary>
  public int? KeepWeekly { get; init; }

  /// <summary>Limits how fast a backup sends, on average. Unlimited by default.</summary>
  public long? MaximumBytesPerSecond { get; init; }

  /// <summary>Whether any rule lets backups go.</summary>
  internal bool HasRetention => KeepLast != null || KeepDaily != null || KeepWeekly != null;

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
      if (Interval is { } interval && (interval < TimeSpan.FromSeconds(1) || interval > TimeSpan.FromDays(366)))
        throw new ArgumentOutOfRangeException(nameof(Interval), interval, "Backups run at least a second and at most 366 days apart.");
    };
    foreach (var (name, count) in new[] { (nameof(KeepLast), KeepLast), (nameof(KeepDaily), KeepDaily), (nameof(KeepWeekly), KeepWeekly) })
      yield return () =>
      {
        if (count < 1)
          throw new ArgumentOutOfRangeException(name, count, $"{name} keeps at least one backup. Omit it to turn it off.");
      };
    yield return () =>
    {
      if (MaximumBytesPerSecond < MinimumBytesPerSecond)
        throw new ArgumentOutOfRangeException(nameof(MaximumBytesPerSecond), MaximumBytesPerSecond,
            $"Backups need at least {MinimumBytesPerSecond} bytes per second.");
    };
  }
}
