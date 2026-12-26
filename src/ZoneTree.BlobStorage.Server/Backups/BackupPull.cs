using System.Diagnostics;
using System.Globalization;
using ZoneTree.BlobStorage.Client;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Another server that this one backs up on a schedule, by reading it over a connection that this side opens.</summary>
/// <param name="Server">The server, and a login that may back it up. Certificates stay the caller's to dispose.</param>
/// <param name="Options">A directory as the location, the interval, and what to keep.</param>
public sealed record BlobBackupPull(ZoneTreeBlobClientOptions Server, BlobBackupOptions Options)
{
  internal void Validate()
  {
    ArgumentNullException.ThrowIfNull(Server);
    ArgumentNullException.ThrowIfNull(Options);
    Options.Validate();
    if (Options.Location is not { IsDirectory: true })
      throw new ArgumentException("A backup of another server needs a directory.");
    if (Options.Interval == null)
      throw new ArgumentException("A backup of another server needs an interval.");
  }
}

/// <summary>Pulls the backups of another server.</summary>
internal sealed class BackupPull(BlobBackupPull pull, BlobMetadata metadata, IZoneTreeLogger logger)
{
  readonly string server = BlobBackupLocation.Describe(pull.Server);
  readonly BlobBackupLocation location = pull.Options.Location;
  readonly BackupWriter writer = new(pull.Options.Location, pull.Options, logger, new());
  long completed;
  long failed;
  long last;

  internal string Location => location.ToString();
  internal long Completed => Interlocked.Read(ref completed);
  internal long Failed => Interlocked.Read(ref failed);

  /// <summary>When the last one completed, in seconds since 1970; zero for none.</summary>
  internal long Last => Interlocked.Read(ref last);

  internal static async Task<BlobBackup> RunAsync(BackupWriter writer, ZoneTreeBlobClientOptions server, BlobBackupLocation location, string name,
      bool takeOver, string refusal, CancellationToken token)
  {
    var origin = await RemoteOrigin.ConnectAsync(server, token).ConfigureAwait(false);
    await using (origin.ConfigureAwait(false))
      return await location.UseAsync(create: true, target => writer.CreateAsync(target, origin, name, takeOver, refusal, token), token).ConfigureAwait(false);
  }

  internal Task RunScheduleAsync(CancellationToken token)
  {
    var ticks = metadata.ReadLastPull(Location);
    if (ticks != 0)
      last = new DateTimeOffset(ticks, TimeSpan.Zero).ToUnixTimeSeconds();
    return BackupSchedule.RunAsync(pull.Options.Interval.Value, ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc), RunAsync, (error, delay) =>
    {
      Interlocked.Increment(ref failed);
      logger.LogError($"The scheduled backup of {server} to {location} failed. It is tried again in {delay}.", error);
    }, token);
  }

  async Task RunAsync(CancellationToken token)
  {
    var started = Stopwatch.GetTimestamp();
    var refusal = metadata.ReadLastPull(Location) == 0 ? null
        : $"The backups of {server} at {location} are gone. Check that the location is mounted. To start anew, pull once by hand and take it over.";
    var backup = await RunAsync(writer, pull.Server, location, null, takeOver: false, refusal, token).ConfigureAwait(false);
    await metadata.PutLastPullAsync(Location, backup.CreatedAt.UtcTicks).ConfigureAwait(false);
    Interlocked.Increment(ref completed);
    Interlocked.Exchange(ref last, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    logger.LogInfo(string.Create(CultureInfo.InvariantCulture,
        $"Backup '{backup.Name}' of {server} completed in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s. It received {backup.SentBytes} bytes and restores {backup.Size}."));
  }
}
