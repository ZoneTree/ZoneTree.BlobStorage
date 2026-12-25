using System.Buffers;
using ZoneTree.AbstractFileStream;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed record BlobContainerSettings(bool Versioning, BlobContainerQuota Quota);

internal sealed record ContainerRecord(long Id, string Name, bool Excluded, BlobContainerSettings Settings, ObjectPermissions Permissions)
{
  internal BlobContainerProperties Properties => new(Name, Excluded, Settings.Versioning, Settings.Quota);
}

internal sealed partial class BlobDatabase : IDisposable
{
  readonly Lock gate = new();
  readonly Dictionary<long, ContainerRecord> catalog = [];
  readonly Dictionary<string, long> names = new(StringComparer.Ordinal);
  readonly Dictionary<long, BlobContainerStore> stores = [];
  Task reclamation = Task.CompletedTask;
  RequestGroup requests = new();

  internal BlobMetadata Metadata { get; }
  internal string DataDirectory { get; }
  internal LocalFileStreamProvider FileStreamProvider { get; } = new();
  internal IZoneTreeLogger Logger { get; }
  internal BlobStorageOptions Options { get; }
  internal LocalVolumes Volumes { get; }

  internal BlobDatabase(string directory, BlobStorageOptions options, IZoneTreeLogger logger, bool requireExisting = false)
  {
    options.Validate();
    DataDirectory = Path.GetFullPath(directory);
    Options = options;
    Logger = logger;
    Metadata = new BlobMetadata(DataDirectory, requireExisting);
    Volumes = new LocalVolumes(this);
    try
    {
      List<long> dropped = [];
      Metadata.ReadContainers(item =>
      {
        catalog.Add(item.Id, item);
        names.Add(item.Name, item.Id);
      }, dropped.Add);
      Directory.CreateDirectory(Volumes.Directory);
      foreach (var item in catalog.Values)
        Open(item, false);
      foreach (var id in dropped)
        ScheduleCleanup(id);
    }
    catch
    {
      Dispose();
      throw;
    }
  }

  internal static byte[] EncodeCatalog(long last, IEnumerable<ContainerRecord> items)
  {
    var output = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, (last, records: items.ToArray()), static (writer, data) =>
    {
      writer.WriteByte(2);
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
    if (reader.ReadByte() != 2)
      throw new InvalidDataException("Unknown catalog version.");
    var nextId = reader.ReadLong();
    if (nextId < 0)
      throw new InvalidDataException("Invalid container sequence.");
    var items = new List<ContainerRecord>();
    for (var count = reader.ReadCount(); count > 0; --count)
    {
      var id = reader.ReadLong();
      var properties = WireBlobs.ReadContainerProperties(ref reader);
      var item = new ContainerRecord(id, properties.Name, properties.ExcludedFromBackups,
          new(properties.Versioning, properties.Quota), WirePermissions.Read(ref reader));
      if (id <= 0 || id > nextId)
        throw new InvalidDataException("Invalid container identity.");
      items.Add(item);
    }
    reader.EnsureEnd();
    return (nextId, items);
  }

  void Open(ContainerRecord item, bool create)
  {
    var records = new BlobRecords(Metadata.Tree, item.Id);
    var store = BlobContainerStore.Open(this, item, records);
    stores.Add(item.Id, store);
    if (!create)
      RecoverVolumes(store);
  }

  void RecoverVolumes(BlobContainerStore store)
  {
    var registry = store.Core.Volumes;
    foreach (var file in Volumes.Kept(store.Id))
      if (!registry.Contains(file))
        Volumes.Delete(store.Id, [file]);
    foreach (var (volume, _) in registry.Snapshot())
    {
      if (volume.State != BlobVolumeState.Open)
        continue;
      var end = Math.Max(BlobVolume.HeaderSize, registry.ReachedOf(volume.Number));
      Volumes.Find(store.Id, volume.Number)?.Seal(end);
      registry.ChangeAsync(volume.Number, current => current with { State = BlobVolumeState.Sealed, End = end }).GetAwaiter().GetResult();
    }
  }

  internal ContainerRecord Create(BlobSession session, string name, bool getOrCreate, bool excluded, BlobContainerSettings settings,
      ObjectPermissions permissions)
  {
    BlobNames.ValidateContainer(name);
    settings.Quota?.Validate();
    permissions?.Validate();
    lock (gate)
    {
      if (names.TryGetValue(name, out var existing))
      {
        if (!getOrCreate)
          throw new BlobContainerAlreadyExistsException($"Container '{name}' already exists.");
        session.Demand(catalog[existing], BlobPermissions.None);
        return catalog[existing];
      }
      if (!session.Admin && !session.CanCreate)
        throw new UnauthorizedAccessException("Creating containers requires server write access.");
      var id = checked(Metadata.Last + 1);
      while (Path.Exists(Volumes.DirectoryOf(id)))
        id = checked(id + 1);
      var item = new ContainerRecord(id, name, excluded, settings, permissions ?? ObjectPermissions.Private(session.Principal));
      // Shared WAL replay preserves the sequence advance before the catalog insert.
      Metadata.Advance(id);
      Open(item, true);
      try { Metadata.Put(item); }
      catch
      {
        stores.Remove(id, out var store);
        store.Dispose();
        throw;
      }
      catalog.Add(id, item);
      names.Add(name, id);
      Metadata.Sync();
      return item;
    }
  }

  internal void Update(long id, Func<ContainerRecord, ContainerRecord> change)
  {
    lock (gate)
    {
      var updated = change(Get(id));
      Metadata.Put(updated);
      catalog[id] = updated;
      Metadata.Sync();
    }
  }

  // The account writer serializes name reuse. Put the grant removals before the
  // login deletion in the shared WAL so a crash cannot leave a deleted name with grants.
  internal void RemoveGrants(string name)
  {
    lock (gate)
    {
      foreach (var item in catalog.Values.Where(c => c.Permissions.Principals.ContainsKey(name)).ToArray())
      {
        var grants = new Dictionary<string, BlobPermissions>(item.Permissions.Principals, StringComparer.Ordinal);
        grants.Remove(name);
        var updated = item with { Permissions = item.Permissions with { Principals = grants } };
        Metadata.Put(updated);
        catalog[item.Id] = updated;
      }
    }
  }

  internal bool Delete(BlobSession session, string name)
  {
    lock (gate)
    {
      if (!names.TryGetValue(name, out var id))
        return false;
      var item = catalog[id];
      session.Demand(item, BlobPermissions.Administer);
      Metadata.Drop(id);
      catalog.Remove(id);
      names.Remove(name);
      stores[id].Delete();
      Metadata.Sync();
      ScheduleCleanup(id);
      return true;
    }
  }

  internal ContainerRecord Get(string name)
  {
    lock (gate)
      return names.TryGetValue(name, out var id) ? catalog[id] : throw new BlobContainerNotFoundException($"Container '{name}' does not exist.");
  }

  internal ContainerRecord Get(long id)
  {
    lock (gate)
      return catalog.GetValueOrDefault(id) ?? throw new BlobContainerNotFoundException($"Container {id} no longer exists.");
  }

  internal BlobContainerStore Store(long id)
  {
    lock (gate)
    {
      Get(id);
      return stores[id];
    }
  }

  internal string[] List(BlobSession session)
  {
    lock (gate)
      return catalog.Values.Where(session.Visible).Select(item => item.Name).Order(StringComparer.Ordinal).ToArray();
  }

  internal BlobServerStatistics Statistics()
  {
    var stats = Snapshot().Select(s => s.Statistics()).ToArray();
    return new(stats.Length, stats.Sum(s => s.Blobs), stats.Sum(s => s.Bytes), Volumes.StoredBytes(), Volumes.BytesWritten, Volumes.BytesRead);
  }

  BlobContainerStore[] Snapshot()
  {
    lock (gate)
      return catalog.Keys.Select(id => stores[id]).ToArray();
  }

  // A request can touch multiple containers. Only requests already in flight
  // at deletion can still hold the old store. New traffic must not delay cleanup.
  internal sealed class RequestGroup : IDisposable
  {
    // One reference belongs to the database until it switches to the next group.
    int references = 1;
    internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal RequestGroup Acquire()
    {
      Interlocked.Increment(ref references);
      return this;
    }

    public void Dispose()
    {
      if (Interlocked.Decrement(ref references) == 0)
        Drained.SetResult();
    }
  }

  internal RequestGroup Enter()
  {
    lock (gate)
      return requests.Acquire();
  }

  // A session can release a multipart writer after the container was dropped.
  // Never let its final seal recreate records in a reclaimed prefix.
  internal RequestGroup TryEnterContainer(long id)
  {
    lock (gate)
      return catalog.ContainsKey(id) ? requests.Acquire() : null;
  }

  // Called under gate or on startup. Serializing cleanup also covers older
  // groups that could still be using a container dropped by a later request.
  void ScheduleCleanup(long id)
  {
    stores.Remove(id, out var store);
    var old = requests;
    requests = new();
    old.Dispose();
    var previous = reclamation;
    reclamation = Task.Run(async () =>
    {
      await previous.ConfigureAwait(false);
      await old.Drained.Task.ConfigureAwait(false);
      try
      {
        store?.Dispose();
        Volumes.DeleteContainer(id);
        FileStreamProvider.SyncDirectory(Volumes.Directory);
        Metadata.Reclaim(id);
      }
      catch (Exception error)
      {
        Logger.LogError($"Cannot reclaim container {id}. Startup will retry.", error);
      }
    });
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
      if (compact || sweep)
        await RunRoundAsync(token, compact, sweep).ConfigureAwait(false);
      if (compact)
        nextCompact = Environment.TickCount64 + compactInterval;
      if (sweep)
        nextSweep = Environment.TickCount64 + sweepInterval;
    }
  }

  internal async Task RunRoundAsync(CancellationToken token, bool compact = true, bool sweep = true)
  {
    using var request = Enter();
    foreach (var store in Snapshot())
    {
      try
      {
        if (sweep)
          await store.Stages.ExpireAsync(token).ConfigureAwait(false);
        if (!compact)
          continue;
        await store.Uploads.DeleteOrphansAsync().ConfigureAwait(false);
        await store.Compaction.CompactAsync(Options.CompactionThreshold, token).ConfigureAwait(false);
        var core = store.Core;
        foreach (var (volume, _) in core.Volumes.Snapshot())
        {
          if (volume.State != BlobVolumeState.Retired ||
              DateTime.UtcNow.Ticks - volume.RetiredTicks < Options.DownloadLease.Ticks ||
              Environment.TickCount64 - core.OpenedTicks < Options.DownloadLease.TotalMilliseconds)
            continue;
          lock (gate)
          {
            if (core.Leases.Keeps(volume.Number))
              continue;
            Volumes.Delete(store.Id, [volume.Number]);
          }
          await core.Volumes.RemoveAsync(volume.Number).ConfigureAwait(false);
        }
      }
      catch (Exception error) when (!token.IsCancellationRequested)
      {
        Logger.LogError($"Maintenance of '{store.Name}' failed.", error);
      }
    }
    if (compact)
      await Metadata.Tree.SyncWalAsync(token).ConfigureAwait(false);
  }

  public void Dispose()
  {
    try
    {
      reclamation.GetAwaiter().GetResult();
      foreach (var store in stores.Values)
        store.Dispose();
      Volumes.Dispose();
    }
    finally { Metadata?.Dispose(); }
  }
}
