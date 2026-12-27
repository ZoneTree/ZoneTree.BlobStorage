using System.Buffers;
using System.Collections.Immutable;
using ZoneTree.AbstractFileStream;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed record BlobContainerSettings(bool Versioning, BlobContainerQuota Quota, BlobContainerRetention Retention);

internal sealed record ContainerRecord(long Id, string Name, bool Excluded, BlobContainerSettings Settings, ObjectPermissions Permissions)
{
  internal BlobContainerProperties Properties => new(Name, Excluded, Settings.Versioning, Settings.Quota, Settings.Retention);
}

internal sealed partial class BlobDatabase : IAsyncDisposable
{
  const byte CatalogFormat = 1;

  internal sealed record Entry(ContainerRecord Item, BlobContainerStore Store);

  // Publish both indexes together after the catalog write is durable. Ordinary
  // requests read a single immutable snapshot without entering the writer gate.
  sealed record Catalog(ImmutableDictionary<string, long> Names, ImmutableDictionary<long, Entry> Entries)
  {
    internal Catalog Add(Entry entry) => new(Names.Add(entry.Item.Name, entry.Item.Id), Entries.Add(entry.Item.Id, entry));
    internal Catalog Remove(ContainerRecord item) => new(Names.Remove(item.Name), Entries.Remove(item.Id));
    internal Catalog Update(ContainerRecord item) => this with
    {
      Entries = Entries.SetItem(item.Id, Entries[item.Id] with { Item = item })
    };

    internal Entry Find(string name) => Names.TryGetValue(name, out var id) ? Entries[id] : null;
  }

  volatile Catalog catalog = new(ImmutableDictionary.Create<string, long>(StringComparer.Ordinal), ImmutableDictionary<long, Entry>.Empty);
  readonly AsyncGate catalogWrites = new();
  readonly Lock retention = new();
  readonly AsyncGate reclaiming = new();
  readonly AsyncGate rounds = new();
  readonly List<Task> cleanups = [];
  readonly List<long> unavailable = [];
  bool loaded;

  internal BlobMetadata Metadata { get; }
  internal BlobDatabaseMaintenance Maintenance { get; }
  internal string DataDirectory { get; }
  internal LocalFileStreamProvider FileStreamProvider { get; } = new();
  internal IZoneTreeLogger Logger { get; }
  internal BlobStorageOptions Options { get; }
  internal LocalVolumes Volumes { get; }
  internal VolumeRecovery Recovery { get; }
  internal DatabaseBackups Backups { get; }
  internal WorkCounts Work { get; } = new();
  internal IReadOnlyList<long> Unavailable => unavailable;

  BlobDatabase(string directory, BlobStorageOptions options, IZoneTreeLogger logger, BlobMetadata metadata, BlobBackupOptions backups)
  {
    DataDirectory = directory;
    Options = options;
    Logger = logger;
    Metadata = metadata;
    Maintenance = new(this);
    Volumes = new LocalVolumes(this);
    Recovery = new VolumeRecovery(this);
    Backups = new DatabaseBackups(this, backups);
  }

  internal static async Task<BlobDatabase> OpenAsync(string directory, BlobStorageOptions options, IZoneTreeLogger logger,
      bool requireExisting = false, BlobBackupOptions backups = null)
  {
    ArgumentNullException.ThrowIfNull(options);
    backups?.Validate();
    directory = Path.GetFullPath(directory);
    logger = new GuardedLogger(logger ?? new ConsoleLogger());
    var metadata = await BlobMetadata.OpenAsync(directory, requireExisting, options, logger).ConfigureAwait(false);
    var database = new BlobDatabase(directory, options, logger, metadata, backups);
    try
    {
      List<long> dropped = [];
      metadata.ReadContainers(database.AddLoaded, dropped.Add, database.LeaveOut);
      Directory.CreateDirectory(database.Volumes.Directory);
      var totals = await metadata.TakeTotalsAsync().ConfigureAwait(false);
      foreach (var store in database.Snapshot())
      {
        var saved = totals.GetValueOrDefault(store.Id);
        await store.LoadAsync(saved == null ? null : BlobTotals.Decode(saved)).ConfigureAwait(false);
        if (saved != null && store.CountedRecords)
          database.Logger.LogWarning($"The saved totals of container '{store.Name}' could not be used. Its records were counted.");
        database.Recovery.Replay(store);
        database.RecoverVolumes(store);
      }
      foreach (var id in dropped)
        database.ScheduleCleanup(id);
      if (metadata.ReadLastBackup() is { Ticks: > 0 } last)
        database.Work.LastBackup = new DateTimeOffset(last.Ticks, TimeSpan.Zero).ToUnixTimeSeconds();
      if (metadata.ReadLastPulled() is > 0 and var pulled)
        database.Work.LastPulled = new DateTimeOffset(pulled, TimeSpan.Zero).ToUnixTimeSeconds();
      database.loaded = true;
      return database;
    }
    catch
    {
      await database.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  internal static byte[] EncodeCatalog(long last, IEnumerable<ContainerRecord> items)
  {
    var output = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, (last, records: items.ToArray()), static (writer, data) =>
    {
      writer.WriteByte(CatalogFormat);
      writer.WriteLong(data.last);
      writer.WriteVarUInt((ulong)data.records.Length);
      foreach (var item in data.records)
      {
        writer.WriteLong(item.Id);
        WireBlobs.WriteContainerProperties(writer, item.Properties);
        WirePermissions.Write(writer, item.Permissions);
      }
    });
    return output.WrittenSpan.ToArray();
  }

  internal static (long Last, List<ContainerRecord> Items) ReadCatalog(byte[] bytes)
  {
    var position = 0;
    if (!CheckedRecords.TryRead(bytes, ref position, out var payload) || position != bytes.Length)
      throw new InvalidDataException("Damaged container catalog.");
    var reader = new FormatReader(payload);
    if (reader.ReadByte() != CatalogFormat)
      throw new InvalidDataException("Unknown catalog format.");
    var nextId = reader.ReadLong();
    if (nextId < 0)
      throw new InvalidDataException("Invalid container sequence.");
    var items = new List<ContainerRecord>();
    for (var count = reader.ReadCount(); count > 0; --count)
    {
      var id = reader.ReadLong();
      var properties = WireBlobs.ReadContainerProperties(ref reader);
      var item = new ContainerRecord(id, properties.Name, properties.ExcludedFromBackups,
          new(properties.Versioning, properties.Quota, properties.Retention), WirePermissions.Read(ref reader));
      if (id <= 0 || id > nextId)
        throw new InvalidDataException("Invalid container identity.");
      items.Add(item);
    }
    reader.EnsureEnd();
    return (nextId, items);
  }

  void AddLoaded(ContainerRecord item)
  {
    // Another container can take the name while the entry of this one is damaged.
    if (catalog.Find(item.Name) == null)
      catalog = catalog.Add(NewEntry(item));
    else
      LeaveOut(item.Id);
  }

  // Its records and volumes stay as they are, for a repair or a look at them.
  void LeaveOut(long id)
  {
    unavailable.Add(id);
    Logger.LogError($"Container {id} is unavailable: its catalog entry is damaged, or another container has its name. Its data stays on disk.");
  }

  Entry NewEntry(ContainerRecord item) => new(item, new BlobContainerStore(this, item, new BlobRecords(Metadata.Tree, item.Id, Metadata.SyncAsync)));

  void RecoverVolumes(BlobContainerStore store)
  {
    var registry = store.Core.Volumes;
    // A damaged record may use a volume without a record, or bytes past the last ones that the others use.
    var held = store.Core.Damage.HoldsVolumes;
    foreach (var file in Volumes.Kept(store.Id))
      if (!held && !registry.Contains(file))
        Volumes.Delete(store.Id, [file]);
    foreach (var (volume, _) in registry.Snapshot())
    {
      if (volume.State != BlobVolumeState.Open)
        continue;
      var end = Math.Max(BlobVolume.HeaderSize, registry.ReachedOf(volume.Number));
      if (held || registry.IsRebuilt(volume.Number))
        end = Math.Max(end, Volumes.FileLength(store.Id, volume.Number));
      Volumes.Find(store.Id, volume.Number)?.Seal(end);
      registry.Seal(volume.Number, end);
    }
  }

  internal async Task<ContainerRecord> CreateAsync(BlobSession session, string name, bool getOrCreate, bool excluded,
      BlobContainerSettings settings, ObjectPermissions permissions, CancellationToken token)
  {
    BlobNames.ValidateContainer(name);
    settings.Quota?.Validate();
    settings.Retention?.Validate();
    permissions?.Validate();
    if (getOrCreate && catalog.Find(name) is { } found)
    {
      session.Demand(found.Item, BlobPermissions.None);
      return found.Item;
    }
    using var held = await catalogWrites.EnterAsync(token).ConfigureAwait(false);
    if (catalog.Find(name) is { } existing)
    {
      if (!getOrCreate)
        throw new BlobContainerAlreadyExistsException($"Container '{name}' already exists.");
      session.Demand(existing.Item, BlobPermissions.None);
      return existing.Item;
    }
    if (!session.Admin && !session.CanCreate)
      throw new UnauthorizedAccessException("Creating containers requires server write access.");
    var id = checked(Metadata.Last + 1);
    while (Path.Exists(Volumes.DirectoryOf(id)))
      id = checked(id + 1);
    permissions ??= session.Principal == null
        ? new ObjectPermissions { Everyone = BlobPermissions.Read | BlobPermissions.Write }
        : ObjectPermissions.Private(session.Principal);
    var item = new ContainerRecord(id, name, excluded, settings, permissions);
    // Shared WAL replay preserves the sequence advance before the catalog insert.
    Metadata.Advance(id);
    var entry = NewEntry(item);
    Metadata.Put(item);
    await Metadata.SyncAsync().ConfigureAwait(false);
    catalog = catalog.Add(entry);
    return item;
  }

  internal async Task UpdateAsync(long id, Func<ContainerRecord, ContainerRecord> change, CancellationToken token)
  {
    using var held = await catalogWrites.EnterAsync(token).ConfigureAwait(false);
    var updated = change(Get(id));
    Metadata.Put(updated);
    await Metadata.SyncAsync().ConfigureAwait(false);
    catalog = catalog.Update(updated);
  }

  // The account writer serializes name reuse. Put the grant removals before the
  // login deletion in the shared WAL so a crash cannot leave a deleted name with grants.
  internal async Task DeleteUserAsync(string name, bool persist)
  {
    using var held = await catalogWrites.EnterAsync().ConfigureAwait(false);
    var next = catalog;
    foreach (var entry in catalog.Entries.Values)
    {
      var item = entry.Item;
      if (!item.Permissions.Principals.ContainsKey(name))
        continue;
      var grants = new Dictionary<string, BlobPermissions>(item.Permissions.Principals, StringComparer.Ordinal);
      grants.Remove(name);
      var updated = item with { Permissions = item.Permissions with { Principals = grants } };
      Metadata.Put(updated);
      next = next.Update(updated);
    }
    if (persist)
      await Metadata.DeleteUserAsync(name).ConfigureAwait(false);
    else
      await Metadata.SyncAsync().ConfigureAwait(false);
    catalog = next;
  }

  internal async Task<bool> DeleteAsync(BlobSession session, string name, CancellationToken token)
  {
    using var held = await catalogWrites.EnterAsync(token).ConfigureAwait(false);
    var entry = catalog.Find(name);
    if (entry == null)
      return false;
    session.Demand(entry.Item, BlobPermissions.Administer);
    Metadata.Drop(entry.Item.Id);
    await Metadata.SyncAsync().ConfigureAwait(false);
    lock (traffic)
    {
      catalog = catalog.Remove(entry.Item);
      leaving.Add(entry.Store);
    }
    ScheduleCleanup(entry.Item.Id, entry.Store);
    entry.Store.Delete();
    return true;
  }

  internal Entry Lookup(string name) => catalog.Find(name)
      ?? throw new BlobContainerNotFoundException($"Container '{name}' does not exist.");

  internal Entry Lookup(long id) => catalog.Entries.GetValueOrDefault(id)
      ?? throw new BlobContainerNotFoundException($"Container {id} no longer exists.");

  internal ContainerRecord Get(string name) => Lookup(name).Item;
  internal ContainerRecord Get(long id) => Lookup(id).Item;
  internal BlobContainerStore Store(long id) => Lookup(id).Store;

  internal string[] List(BlobSession session) => catalog.Entries.Values.Select(e => e.Item)
      .Where(session.Visible).Select(item => item.Name).Order(StringComparer.Ordinal).ToArray();

  internal BlobServerStatistics Statistics()
  {
    var stats = Snapshot().Select(s => s.Statistics()).ToArray();
    return new(stats.Length, stats.Sum(s => s.Blobs), stats.Sum(s => s.Bytes), Volumes.StoredBytes(), Volumes.BytesWritten, Volumes.BytesRead);
  }

  // The traffic of deleted containers stays in the server's totals, which must never go down. A container's own
  // requests can still count after its deletion, until the last of them releases its store.
  readonly Lock traffic = new();
  readonly HashSet<BlobContainerStore> leaving = [];
  BlobTraffic departed;

  /// <summary>The containers, and what the requests of all containers moved since startup.</summary>
  internal (BlobContainerStore[] Stores, BlobTraffic Traffic) ReadStores()
  {
    lock (traffic)
    {
      var stores = Snapshot();
      return (stores, stores.Concat(leaving).Aggregate(departed, static (total, store) => total + store.Core.Counts.Traffic));
    }
  }

  void Depart(BlobContainerStore store)
  {
    lock (traffic)
      if (leaving.Remove(store))
        departed += store.Core.Counts.Traffic;
  }

  /// <summary>Runs a short action while no container comes or goes and no volume is deleted. Returns the containers of that moment.</summary>
  internal async Task<(long Last, ContainerRecord[] Items)> FreezeAsync(Action<ContainerRecord[]> action, CancellationToken token)
  {
    using var held = await catalogWrites.EnterAsync(token).ConfigureAwait(false);
    lock (retention)
    {
      ContainerRecord[] items = [.. catalog.Entries.Values.Select(entry => entry.Item).OrderBy(item => item.Id)];
      action(items);
      return (Metadata.Last, items);
    }
  }

  internal BlobContainerStore[] Snapshot() => catalog.Entries.Values.Select(entry => entry.Store).ToArray();

  // A session can release a multipart writer after the container was dropped.
  // Never let its final seal recreate records in a reclaimed prefix.
  internal BlobContainerStore.Lease? TryEnterContainer(long id) => catalog.Entries.GetValueOrDefault(id)?.Store.TryAcquire();

  // Called by the catalog writer or during recovery. Wait for this store alone
  // before queuing the scan so a busy store never delays another deletion.
  void ScheduleCleanup(long id, BlobContainerStore store = null)
  {
    cleanups.RemoveAll(static task => task.IsCompleted);
    cleanups.Add(CleanupAsync(id, store));
  }

  async Task CleanupAsync(long id, BlobContainerStore store)
  {
    if (store != null)
    {
      await store.Drained.ConfigureAwait(false);
      Depart(store);
    }
    else
      await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    using var held = await reclaiming.EnterAsync().ConfigureAwait(false);
    try
    {
      Volumes.DeleteContainer(id);
      FileStreamProvider.SyncDirectory(Volumes.Directory);
      await Metadata.ReclaimAsync(id).ConfigureAwait(false);
    }
    catch (Exception error)
    {
      Logger.LogError($"Cannot reclaim container {id}. Startup will retry.", error);
    }
  }

  internal async Task MaintainAsync(CancellationToken token)
  {
    var compactInterval = (long)Math.Ceiling(Options.CompactionInterval.TotalMilliseconds);
    var sweepInterval = (long)Math.Ceiling(Options.StageSweepInterval.TotalMilliseconds);
    var nextCompact = Environment.TickCount64 + compactInterval;
    var nextSweep = Environment.TickCount64 + sweepInterval;
    while (!token.IsCancellationRequested)
    {
      var delay = Math.Min(nextCompact, nextSweep) - Environment.TickCount64;
      if (delay > 0)
        await Task.Delay((int)Math.Min(int.MaxValue, delay), token).ConfigureAwait(false);
      var now = Environment.TickCount64;
      var compact = now >= nextCompact;
      var sweep = now >= nextSweep;
      try
      {
        if (compact || sweep)
          await RunRoundAsync(token, compact ? VolumeCompaction.Automatic : VolumeCompaction.None, sweep).ConfigureAwait(false);
      }
      catch (Exception error) when (!token.IsCancellationRequested)
      {
        // The disk may take the sync of the next round.
        Logger.LogError("A maintenance round failed. The next one tries again.", error);
      }
      if (compact)
        nextCompact = Environment.TickCount64 + compactInterval;
      if (sweep)
        nextSweep = Environment.TickCount64 + sweepInterval;
    }
  }

  internal enum VolumeCompaction { None, Automatic, Manual }

  internal async Task RunRoundAsync(CancellationToken token, VolumeCompaction compaction = VolumeCompaction.Automatic, bool sweep = true)
  {
    // Manual rounds and the background loop share the entire sweep, including
    // orphan and volume removal. Each store lease keeps its files alive.
    using var round = await rounds.EnterAsync(token).ConfigureAwait(false);
    foreach (var store in Snapshot())
    {
      token.ThrowIfCancellationRequested();
      using var lease = store.TryAcquire();
      if (lease == null)
        continue;
      try
      {
        store.Core.Leases.Expire();
        // What a restart finds after an unfinished change can use any of the bytes there are.
        if (store.HasUnfinishedChange)
          continue;
        if (sweep)
        {
          await store.Stages.ExpireAsync(token).ConfigureAwait(false);
          await store.Retention.ApplyAsync(DateTime.UtcNow.Ticks, token).ConfigureAwait(false);
        }
        if (compaction == VolumeCompaction.None)
          continue;
        // A damaged record may own what no other record does.
        if (!store.Core.Damage.HoldsParts)
          await store.Uploads.DeleteOrphansAsync(token).ConfigureAwait(false);
        if (store.Core.Damage.HoldsVolumes)
          continue;
        await store.Compaction.CompactAsync(compaction == VolumeCompaction.Manual, token).ConfigureAwait(false);
        var core = store.Core;
        foreach (var (volume, _) in core.Volumes.Snapshot())
        {
          if (volume.State != BlobVolumeState.Retired ||
              DateTime.UtcNow.Ticks - volume.RetiredTicks < Options.DownloadLease.Ticks ||
              Environment.TickCount64 - core.OpenedTicks < Options.DownloadLease.TotalMilliseconds)
            continue;
          BlobDownloadLeases.Removal<long>? removal;
          lock (retention)
            removal = core.Leases.TryRemoveVolume(volume.Number);
          if (removal == null)
            continue;
          using (removal)
          {
            Volumes.Delete(store.Id, [volume.Number]);
            core.Volumes.Remove(volume.Number);
          }
        }
      }
      catch (BlobContainerNotFoundException) when (store.IsDeleted) { }
      catch (Exception error) when (compaction != VolumeCompaction.Manual && !token.IsCancellationRequested)
      {
        Interlocked.Increment(ref Work.FailedContainers);
        Logger.LogError($"Maintenance of '{store.Name}' failed.", error);
      }
    }
    if (compaction != VolumeCompaction.None || sweep)
      await Metadata.SyncAsync().ConfigureAwait(false);
    Interlocked.Increment(ref Work.Rounds);
  }

  public async ValueTask DisposeAsync()
  {
    try
    {
      Backups.Stop();
      await Maintenance.StopAsync().ConfigureAwait(false);
      Backups.Dispose();
      await Task.WhenAll(cleanups).ConfigureAwait(false);
      await Recovery.DrainAsync().ConfigureAwait(false);
      Volumes.Dispose();
      if (loaded)
        SaveTotals();
    }
    finally { Metadata.Dispose(); }
  }

  // Nothing changes the records any more. A container without saved totals only
  // takes longer to open, so a failure here does not fail the shutdown.
  void SaveTotals()
  {
    foreach (var store in Snapshot())
    {
      try
      {
        if (store.Close() is { } totals)
          Metadata.PutTotals(store.Id, totals);
      }
      catch (Exception error)
      {
        Logger.LogWarning($"Could not save the totals of container '{store.Name}'. The next start counts its records. {error.Message}");
      }
    }
  }
}
