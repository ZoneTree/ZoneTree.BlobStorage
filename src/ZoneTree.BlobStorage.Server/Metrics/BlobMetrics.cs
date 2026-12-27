using System.Buffers;
using System.Diagnostics.Metrics;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// What a monitoring system collects from a server. One table defines the metrics, which the server's meter and its
/// Prometheus text both report. The work that is measured only counts. Everything else is read when it is collected,
/// from memory but for the free space of the disk.
/// </summary>
internal sealed class BlobMetrics : IDisposable
{
  sealed record Instrument(string Name, string Unit, bool Counts, string Description, Func<Reading, IEnumerable<Measurement<long>>> Read);

  const string RequestDuration = "ztblob.request.duration";
  const string RequestDurationHelp = "Time to answer a request that succeeded. A stream lasts until its reader has it all.";
  const string FlushDuration = "ztblob.flush.duration";
  const string FlushDurationHelp = "Time the disk took to make writes durable.";

  readonly BlobDatabase database;
  readonly BlobUsers users;
  readonly ConnectionCounts connections;
  readonly OperationCounts[] operations;
  readonly FlushCounts[] flushes;
  readonly List<Instrument> instruments = [];
  readonly Meter meter;

  internal BlobMetrics(object server, BlobDatabase database, BlobUsers users, ConnectionCounts connections,
      IEnumerable<OperationCounts> operations, bool containers, IReadOnlyList<BackupPull> pulls)
  {
    this.database = database;
    this.users = users;
    this.connections = connections;
    this.operations = [.. operations.OrderBy(operation => operation.Name, StringComparer.Ordinal)];
    flushes = [database.Metadata.Flushes, database.Volumes.Flushes];
    Define();
    DefinePulls(pulls);
    if (containers)
      DefineContainers();

    meter = new Meter(new MeterOptions(ZoneTreeBlobServer.MeterName)
    {
      Version = Version,
      Scope = server
    });
    foreach (var instrument in instruments)
    {
      if (instrument.Counts)
        meter.CreateObservableCounter(instrument.Name, () => Observe(instrument), instrument.Unit, instrument.Description);
      else
        meter.CreateObservableGauge(instrument.Name, () => Observe(instrument), instrument.Unit, instrument.Description);
    }
    var advice = new InstrumentAdvice<double> { HistogramBucketBoundaries = LatencyHistogram.Bounds };
    var requests = meter.CreateHistogram(RequestDuration, "s", RequestDurationHelp, advice: advice);
    foreach (var operation in this.operations)
      operation.Durations.Publish(requests, new("operation", operation.Name));
    var syncs = meter.CreateHistogram(FlushDuration, "s", FlushDurationHelp, advice: advice);
    foreach (var flush in flushes)
      flush.Durations.Publish(syncs, new("target", flush.Target));
  }

  static string Version => typeof(BlobMetrics).Assembly.GetName().Version?.ToString(3);

  /// <summary>What one collection reads. Its values are read once, when a metric first needs them.</summary>
  sealed class Reading(BlobMetrics metrics)
  {
    readonly BlobDatabase database = metrics.database;
    (BlobContainerStore[] Stores, BlobTraffic Traffic)? contents;
    StoreReading[] stores;
    BlobMaintenanceStatus tree;
    (long Free, long Size)? disk;

    (BlobContainerStore[] Stores, BlobTraffic Traffic) Contents => contents ??= database.ReadStores();
    internal BlobTraffic Traffic => Contents.Traffic;
    internal StoreReading[] Stores => stores ??= [.. Contents.Stores.Select(store => new StoreReading(store))];
    internal BlobMaintenanceStatus Tree => tree ??= database.Maintenance.Status();
    internal (long Free, long Size) Disk => disk ??= ReadDisk(database.DataDirectory);

    static (long, long) ReadDisk(string directory)
    {
      try
      {
        var drive = new DriveInfo(directory);
        return (drive.AvailableFreeSpace, drive.TotalSize);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException)
      {
        return (0, 0);
      }
    }
  }

  sealed class StoreReading
  {
    internal readonly BlobContainerStore Store;
    internal readonly BlobContainerStatistics Statistics;
    internal readonly long Reclaimable;

    internal StoreReading(BlobContainerStore store)
    {
      Store = store;
      (var stored, Reclaimable) = store.Core.Volumes.Space();
      Statistics = store.Core.Counts.Statistics(store.Name, stored);
    }
  }

  void Define()
  {
    Gauge("ztblob.build.info", null, "The server's version, as a label. Always 1.", _ => [new(1, Tag("version", Version))]);
    Gauge("ztblob.draining", null, "1 while the server drains, otherwise 0.", _ => users.Draining ? 1 : 0);

    Counter("ztblob.requests", "{request}", "Requests and download streams that ended, by operation and result.",
        _ => operations.SelectMany(static operation => operation.Results().Select(result =>
            new Measurement<long>(result.Count, Tag("operation", operation.Name), Tag("result", result.Result)))));
    Gauge("ztblob.requests.active", "{request}", "Requests, streams and leased downloads in progress on open connections.",
        _ => users.Connections.Values.Sum(static session => session.Activity.Active));
    Gauge("ztblob.connections.active", "{connection}", "Open connections that logged in.", _ => users.Connections.Count);
    Counter("ztblob.connections.opened", "{connection}", "Connections that logged in.", _ => connections.Opened);
    Counter("ztblob.connections.refused", "{connection}", "Connections that ended before they logged in, by reason.",
        _ => connections.Refused().Select(static refused => new Measurement<long>(refused.Count, Tag("reason", refused.Reason))));

    Counter("ztblob.blobs.uploaded", "{blob}", "Blobs and appends written.", static read => read.Traffic.Uploads);
    Counter("ztblob.blobs.downloaded", "{blob}", "Blobs and ranges downloaded.", static read => read.Traffic.Downloads);
    Counter("ztblob.blobs.deleted", "{blob}", "Blobs deleted, including blobs and staged blobs that expired.", static read => read.Traffic.Deletes);
    Counter("ztblob.uploaded", "By", "Bytes of the blobs and appends written.", static read => read.Traffic.BytesWritten);
    Counter("ztblob.downloaded", "By", "Bytes of the blobs and ranges downloaded.", static read => read.Traffic.BytesRead);
    Counter("ztblob.volumes.written", "By", "Bytes written to volumes, including those that compaction moved.", _ => database.Volumes.BytesWritten);
    Counter("ztblob.volumes.read", "By", "Bytes read from volumes, including those that compaction moved.", _ => database.Volumes.BytesRead);

    Gauge("ztblob.containers", "{container}", "Containers.", static read => read.Stores.Length);
    Gauge("ztblob.containers.halted", "{container}",
        "Containers that take no writes until a restart, because a change to them may be half stored.",
        static read => read.Stores.Count(static store => store.Store.HasUnfinishedChange));
    Gauge("ztblob.containers.unavailable", "{container}", "Containers that could not be opened at startup.", _ => database.Unavailable.Count);
    Gauge("ztblob.records.damaged", "{record}", "Damaged records found since startup that were not deleted or overwritten.",
        static read => read.Stores.Sum(static store => (long)store.Store.Core.Damage.Count));
    Gauge("ztblob.blobs", "{blob}", "Current and staged blobs.", static read => read.Stores.Sum(static store => store.Statistics.Blobs));
    Gauge("ztblob.blobs.size", "By", "Bytes of the current and staged blobs.", static read => read.Stores.Sum(static store => store.Statistics.Bytes));
    Gauge("ztblob.versions", "{version}", "Earlier versions of blobs.", static read => read.Stores.Sum(static store => store.Statistics.Versions));
    Gauge("ztblob.versions.size", "By", "Bytes of the earlier versions of blobs.",
        static read => read.Stores.Sum(static store => store.Statistics.VersionBytes));
    Gauge("ztblob.parts.size", "By", "Bytes of the parts of uploads that have not ended.",
        static read => read.Stores.Sum(static store => store.Statistics.UploadBytes));
    Gauge("ztblob.storage.size", "By", "Bytes that volumes and inline blobs take on disk, with the space that is yet to be reclaimed.",
        static read => read.Stores.Sum(static store => store.Statistics.StoredBytes));
    Gauge("ztblob.storage.reclaimable", "By", "Bytes of volumes that no blob, version or part uses.",
        static read => read.Stores.Sum(static store => store.Reclaimable));
    // An unreadable file system has no size, and reports nothing rather than a full disk.
    Gauge("ztblob.disk.free", "By", "Free bytes of the file system that holds the data directory.",
        static read => read.Disk.Size == 0 ? [] : [new(read.Disk.Free)]);
    Gauge("ztblob.disk.size", "By", "Size of the file system that holds the data directory.",
        static read => read.Disk.Size == 0 ? [] : [new(read.Disk.Size)]);

    Counter("ztblob.flush.failures", "{flush}", "Flushes that the disk failed, by target.",
        _ => flushes.Select(static flush => new Measurement<long>(flush.Failures, Tag("target", flush.Target))));
    Gauge("ztblob.metadata.records", "{record}", "Records in the metadata tree, by the segments that hold them.", static read =>
    [
      new(read.Tree.InMemoryRecordCount, Tag("segment", "memory")),
      new(read.Tree.DiskSegmentRecordCount, Tag("segment", "disk")),
      new(read.Tree.BottomSegmentRecordCounts.Sum(), Tag("segment", "bottom"))
    ]);
    Gauge("ztblob.metadata.segments", "{segment}", "Segments of the metadata tree: frozen in memory until a merge writes them, or at the bottom.",
        static read =>
    [
      new(read.Tree.ReadOnlySegmentCount, Tag("segment", "frozen")),
      new(read.Tree.BottomSegmentRecordCounts.Count, Tag("segment", "bottom"))
    ]);
    Gauge("ztblob.metadata.merging", null, "1 while the metadata tree merges segments, otherwise 0.", static read => read.Tree.IsMerging ? 1 : 0);

    var work = database.Work;
    Counter("ztblob.maintenance.rounds", "{round}", "Rounds of background maintenance completed.", _ => Interlocked.Read(ref work.Rounds));
    Counter("ztblob.maintenance.failures", "{container}", "Containers whose maintenance failed in a round.",
        _ => Interlocked.Read(ref work.FailedContainers));
    Counter("ztblob.compaction.volumes", "{volume}", "Volumes emptied for deletion.", _ => Interlocked.Read(ref work.CompactedVolumes));
    Counter("ztblob.compaction.moved", "By", "Bytes copied out of volumes to empty them.", _ => Interlocked.Read(ref work.MovedBytes));
    Counter("ztblob.expired", "{item}", "Staged blobs, blobs, earlier versions and idle uploads deleted because of their age or number.", _ =>
    [
      new(Interlocked.Read(ref work.ExpiredStages), Tag("kind", "stage")),
      new(Interlocked.Read(ref work.ExpiredBlobs), Tag("kind", "blob")),
      new(Interlocked.Read(ref work.ExpiredVersions), Tag("kind", "version")),
      new(Interlocked.Read(ref work.ExpiredUploads), Tag("kind", "upload"))
    ]);
    Counter("ztblob.backups", "{backup}", "Online backups, by result.", _ =>
    [
      new(Interlocked.Read(ref work.Backups), Tag("result", OperationCounts.Succeeds)),
      new(Interlocked.Read(ref work.FailedBackups), Tag("result", "failed"))
    ]);
    Counter("ztblob.backup.sent", "By", "Bytes that backups sent to their location.", _ => Interlocked.Read(ref work.BackupBytes));
    Gauge("ztblob.backup.last_duration", "s", "Time the last backup took, in whole seconds. Absent until one completed since startup.",
        _ => Interlocked.Read(ref work.LastBackupMilliseconds) is var last and not 0 ? [new((last + 999) / 1000)] : []);
    Gauge("ztblob.backup.last_success.timestamp", "s", "When the last backup completed, in seconds since 1970. Absent without one.",
        _ => Interlocked.Read(ref work.LastBackup) is var last and not 0 ? [new(last)] : []);
    Gauge("ztblob.backup.last_pulled.timestamp", "s", "When a client last completed a backup it pulled from here, in seconds since 1970. Absent without one.",
        _ => Interlocked.Read(ref work.LastPulled) is var last and not 0 ? [new(last)] : []);
  }

  void DefinePulls(IReadOnlyList<BackupPull> pulls)
  {
    Counter("ztblob.pulls", "{backup}", "Scheduled backups of other servers, by location and result.", _ => pulls.SelectMany(static pull => new Measurement<long>[]
    {
      new(pull.Completed, Tag("location", pull.Location), Tag("result", OperationCounts.Succeeds)),
      new(pull.Failed, Tag("location", pull.Location), Tag("result", "failed"))
    }));
    Gauge("ztblob.pull.last_success.timestamp", "s", "When the last backup of another server completed, by location, in seconds since 1970. Absent without one.",
        _ => pulls.Where(static pull => pull.Last != 0).Select(static pull => new Measurement<long>(pull.Last, Tag("location", pull.Location))));
  }

  void DefineContainers()
  {
    Each("blobs", "{blob}", false, "Current and staged blobs of a container.", static store => store.Statistics.Blobs);
    Each("blobs.size", "By", false, "Bytes of the current and staged blobs of a container.", static store => store.Statistics.Bytes);
    Each("versions", "{version}", false, "Earlier versions of the blobs of a container.", static store => store.Statistics.Versions);
    Each("versions.size", "By", false, "Bytes of the earlier versions of the blobs of a container.", static store => store.Statistics.VersionBytes);
    Each("parts.size", "By", false, "Bytes of the parts of a container's uploads that have not ended.", static store => store.Statistics.UploadBytes);
    Each("storage.size", "By", false, "Bytes that a container takes on disk.", static store => store.Statistics.StoredBytes);
    Each("quota.blobs", "{blob}", false, "The blobs a container's quota allows. Absent without a limit.",
        static store => store.Store.Settings.Quota?.MaximumBlobs);
    Each("quota.size", "By", false, "The bytes a container's quota allows for blobs, versions and parts. Absent without a limit.",
        static store => store.Store.Settings.Quota?.MaximumBytes);
    Each("blobs.uploaded", "{blob}", true, "Blobs and appends written to a container.", static store => store.Statistics.Uploads);
    Each("blobs.downloaded", "{blob}", true, "Blobs and ranges downloaded from a container.", static store => store.Statistics.Downloads);
    Each("blobs.deleted", "{blob}", true, "Blobs deleted from a container.", static store => store.Statistics.Deletes);
    Each("uploaded", "By", true, "Bytes written to a container.", static store => store.Statistics.BytesWritten);
    Each("downloaded", "By", true, "Bytes downloaded from a container.", static store => store.Statistics.BytesRead);

    void Each(string name, string unit, bool counts, string description, Func<StoreReading, long?> value)
        => instruments.Add(new("ztblob.container." + name, unit, counts, description, read => read.Stores
            .Select(store => (store.Store.Name, Value: value(store))).Where(static store => store.Value.HasValue)
            .Select(static store => new Measurement<long>(store.Value.Value, Tag("container", store.Name)))));
  }

  static KeyValuePair<string, object> Tag(string key, object value) => new(key, value);

  void Counter(string name, string unit, string description, Func<Reading, IEnumerable<Measurement<long>>> read)
      => instruments.Add(new(name, unit, true, description, read));

  void Counter(string name, string unit, string description, Func<Reading, long> read) => Counter(name, unit, description, One(read));

  void Gauge(string name, string unit, string description, Func<Reading, IEnumerable<Measurement<long>>> read)
      => instruments.Add(new(name, unit, false, description, read));

  void Gauge(string name, string unit, string description, Func<Reading, long> read) => Gauge(name, unit, description, One(read));

  static Func<Reading, IEnumerable<Measurement<long>>> One(Func<Reading, long> read) => reading => [new(read(reading))];

  // A listener can collect at any time, also while the server closes its files.
  Measurement<long>[] Observe(Instrument instrument)
  {
    if (!database.Maintenance.TryEnter())
      return [];
    try { return [.. instrument.Read(new Reading(this))]; }
    finally { database.Maintenance.Leave(); }
  }

  /// <summary>Writes every metric as Prometheus text.</summary>
  /// <exception cref="ObjectDisposedException">The server closed.</exception>
  internal void Write(IBufferWriter<byte> output)
  {
    ArgumentNullException.ThrowIfNull(output);
    ObjectDisposedException.ThrowIf(!database.Maintenance.TryEnter(), typeof(ZoneTreeBlobServer));
    try
    {
      var text = new PrometheusText(output);
      var reading = new Reading(this);
      foreach (var instrument in instruments)
      {
        var name = PrometheusText.NameOf(instrument.Name, instrument.Unit, instrument.Counts);
        text.Family(name, instrument.Counts ? "counter" : "gauge", instrument.Description);
        foreach (var measurement in instrument.Read(reading))
          text.Sample(name, measurement.Value, measurement.Tags);
      }
      var duration = PrometheusText.NameOf(RequestDuration, "s", counts: false);
      text.Family(duration, "histogram", RequestDurationHelp);
      foreach (var operation in operations)
        if (operation.Durations.Count != 0)
          text.Histogram(duration, operation.Durations, Tag("operation", operation.Name));
      duration = PrometheusText.NameOf(FlushDuration, "s", counts: false);
      text.Family(duration, "histogram", FlushDurationHelp);
      foreach (var flush in flushes)
        text.Histogram(duration, flush.Durations, Tag("target", flush.Target));
      text.Flush();
    }
    finally { database.Maintenance.Leave(); }
  }

  public void Dispose() => meter.Dispose();
}
