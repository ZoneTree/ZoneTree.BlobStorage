using System.Diagnostics;
using System.Globalization;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Backs up a database to its location, on request and on its schedule, and lets clients pull backups of it.</summary>
internal sealed class DatabaseBackups : IBackupOrigin, IDisposable
{
  readonly BlobDatabase database;
  readonly BlobBackupOptions options;
  readonly BlobBackupLocation location;
  readonly BackupWriter writer;
  readonly AsyncGate gate = new();
  readonly CancellationTokenSource closing = new();
  readonly Guid run = Guid.NewGuid();

  internal DatabaseBackups(BlobDatabase database, BlobBackupOptions options)
  {
    this.database = database;
    this.options = options ?? new();
    this.options.Validate();
    location = this.options.Location ?? BlobBackupLocation.InDirectory(Path.Combine(database.DataDirectory, "backups"));
    writer = new(location, this.options, database.Logger, Work);
  }

  WorkCounts Work => database.Work;

  /// <summary>Ends the backups under way and refuses more.</summary>
  internal void Stop() => closing.Cancel();

  public void Dispose() => closing.Dispose();

  public Guid Store => database.Metadata.StoreId;

  async Task<IBackupSnapshot> IBackupOrigin.FreezeAsync(KnownRecords known, CancellationToken token)
      => await BackupSnapshot.TakeAsync(database, run, known, CompleteAsync, token).ConfigureAwait(false);

  Task CompleteAsync(BlobBackup backup)
  {
    Interlocked.Exchange(ref Work.LastBackup, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    return database.Metadata.PutLastBackupAsync(location.ToString(), backup.CreatedAt.UtcTicks);
  }

  /// <summary>Reads the ID that a client's backups know this storage by.</summary>
  internal async Task<Guid> ReadStoreAsync()
  {
    // It must not change once a location has it.
    await database.Metadata.SyncAsync().ConfigureAwait(false);
    return Store;
  }

  /// <summary>Takes a snapshot for a client.</summary>
  internal Task<BackupSnapshot> LendAsync(KnownRecords known, string user, CancellationToken token)
      => BackupSnapshot.TakeAsync(database, run, known, _ =>
      {
        var now = DateTime.UtcNow;
        Interlocked.Exchange(ref Work.LastPulled, new DateTimeOffset(now).ToUnixTimeSeconds());
        database.Logger.LogInfo($"'{user}' completed a backup of this server.");
        return database.Metadata.PutLastPulledAsync(now.Ticks);
      }, token);

  async Task<T> RunAsync<T>(bool create, Func<IBackupTarget, CancellationToken, Task<T>> use, CancellationToken token)
  {
    ObjectDisposedException.ThrowIf(!database.Maintenance.TryEnter(), database);
    try
    {
      using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closing.Token);
      return await location.UseAsync(create, target => use(target, linked.Token), linked.Token).ConfigureAwait(false);
    }
    finally
    {
      database.Maintenance.Leave();
    }
  }

  internal async Task<IReadOnlyList<BlobBackup>> ListAsync(CancellationToken token)
  {
    try
    {
      return await RunAsync(false, BackupReader.ListAsync, token).ConfigureAwait(false);
    }
    catch (DirectoryNotFoundException)
    {
      return [];
    }
  }

  internal async Task<BlobBackup> ExecuteAsync(BackupRequest request, CancellationToken token)
  {
    if (request.Action == BackupAction.Verify && !request.Option)
      return await RunAsync(false, (target, stop) => BackupReader.VerifyAsync(target, request.Name, removeDamaged: false, stop), token).ConfigureAwait(false);
    switch (request.Action)
    {
      case BackupAction.Create when request.Name != null:
        BackupNames.ValidateNew(request.Name);
        break;
      case BackupAction.Delete:
        BackupNames.ValidatePoint(request.Name);
        break;
    }
    using var held = await gate.EnterAsync(token).ConfigureAwait(false);
    return request.Action switch
    {
      BackupAction.Create => await CreateAsync(request.Name, request.Option, token).ConfigureAwait(false),
      BackupAction.Verify => await RunAsync(false, (target, stop) => writer.RepairAsync(target, Store, request.Name, stop), token).ConfigureAwait(false),
      BackupAction.Delete => await RunAsync(false, (target, stop) => writer.DeleteAsync(target, Store, request.Name, stop), token).ConfigureAwait(false),
      _ => throw new ArgumentOutOfRangeException(nameof(request))
    };
  }

  async Task<BlobBackup> CreateAsync(string name, bool takeOver, CancellationToken token)
  {
    var started = Stopwatch.GetTimestamp();
    try
    {
      await ReadStoreAsync().ConfigureAwait(false);
      // The disk or the share that has the backups may not be mounted. A full backup would then fill the disk below it.
      var refusal = options.Location != null && database.Metadata.ReadLastBackup().Location == location.ToString()
          ? $"The backups of this storage at {location} are gone. Check that the location is mounted, or take it over to start anew." : null;
      var backup = await RunAsync(true, (target, stop) => writer.CreateAsync(target, this, name, takeOver, refusal, stop), token).ConfigureAwait(false);
      var elapsed = Stopwatch.GetElapsedTime(started);
      Interlocked.Exchange(ref Work.LastBackupMilliseconds, (long)elapsed.TotalMilliseconds);
      Interlocked.Increment(ref Work.Backups);
      database.Logger.LogInfo(string.Create(CultureInfo.InvariantCulture,
          $"Backup '{backup.Name}' completed in {elapsed.TotalSeconds:0.0} s. It sent {backup.SentBytes} bytes and restores {backup.Size}."));
      return backup;
    }
    catch
    {
      Interlocked.Increment(ref Work.FailedBackups);
      throw;
    }
  }

  /// <summary>Creates backups at the configured interval until the token ends it.</summary>
  internal Task RunScheduleAsync(CancellationToken token)
  {
    if (options.Interval is not { } interval)
      return Task.CompletedTask;
    var (last, ticks) = database.Metadata.ReadLastBackup();
    return BackupSchedule.RunAsync(interval, last == location.ToString() ? new DateTime(ticks, DateTimeKind.Utc) : null,
        async stop => await ExecuteAsync(new(BackupAction.Create, null), stop).ConfigureAwait(false),
        (error, delay) => database.Logger.LogError($"The scheduled backup to {location} failed. It is tried again in {delay}.", error), token);
  }
}
