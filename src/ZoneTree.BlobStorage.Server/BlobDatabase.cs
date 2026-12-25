using System.Buffers;
using System.Globalization;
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
  readonly HashSet<long> dropped = [];
  readonly FileStream ownership;
  long nextId;
  int active;

  internal string DataDirectory { get; }
  internal LocalFileStreamProvider FileStreamProvider { get; } = new();
  internal IZoneTreeLogger Logger { get; }
  internal BlobStorageOptions Options { get; }
  internal LocalVolumes Volumes { get; }

  internal BlobDatabase(string directory, BlobStorageOptions options, IZoneTreeLogger logger)
  {
    options.Validate();
    DataDirectory = Path.GetFullPath(directory);
    Options = options;
    Logger = logger;
    Directory.CreateDirectory(DataDirectory);
    ownership = new FileStream(Path.Combine(DataDirectory, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    Volumes = new LocalVolumes(this);
    try
    {
      Directory.CreateDirectory(Volumes.Directory);
      Directory.CreateDirectory(RecordsDirectory);
      if (File.Exists(CatalogPath))
      {
        var data = ReadCatalog(File.ReadAllBytes(CatalogPath));
        nextId = data.Last;
        foreach (var item in data.Items)
        {
          catalog.Add(item.Id, item);
          names.Add(item.Name, item.Id);
        }
      }
      else if (Directory.EnumerateFileSystemEntries(RecordsDirectory).Any() || Volumes.Containers().Count != 0)
        throw new InvalidDataException("Missing container catalog.");
      else
      {
        Save();
        FileStreamProvider.SyncDirectory(DataDirectory);
      }
      // A crash between publishing the catalog and unlinking a directory can leave obsolete files.
      foreach (var path in Directory.GetDirectories(RecordsDirectory))
        if (long.TryParse(Path.GetFileName(path), out var id) && id > 0 && id <= nextId && !catalog.ContainsKey(id))
          dropped.Add(id);
      foreach (var id in Volumes.Containers())
        if (id > 0 && id <= nextId && !catalog.ContainsKey(id))
          dropped.Add(id);
      Cleanup();
      foreach (var item in catalog.Values)
        Open(item, false);
    }
    catch
    {
      Dispose();
      throw;
    }
  }

  string RecordsDirectory => Path.Combine(DataDirectory, "records");
  string CatalogPath => Path.Combine(DataDirectory, "catalog");
  string PathOf(long id) => Path.Combine(RecordsDirectory, id.ToString(CultureInfo.InvariantCulture));

  internal static byte[] EncodeCatalog(long last, IEnumerable<ContainerRecord> items)
  {
    var output = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, (last, records: items.ToArray()), static (writer, data) =>
    {
      writer.WriteByte(1);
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

  static (long Last, List<ContainerRecord> Items) ReadCatalog(byte[] bytes)
  {
    var position = 0;
    if (!CheckedRecords.TryRead(bytes, ref position, out var payload) || position != bytes.Length)
      throw new InvalidDataException("Damaged container catalog.");
    var reader = new FormatReader(payload);
    if (reader.ReadByte() != 1)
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

  void Save()
  {
    var path = CatalogPath + ".tmp";
    using (var file = File.Create(path))
    {
      file.Write(EncodeCatalog(nextId, catalog.Values));
      file.Flush(true);
    }
    File.Move(path, CatalogPath, overwrite: true);
  }

  void Open(ContainerRecord item, bool create)
  {
    var records = new BlobRecords(PathOf(item.Id), create);
    try
    {
      var store = BlobContainerStore.Open(this, item, records);
      if (create)
        FileStreamProvider.SyncDirectory(RecordsDirectory);
      else
        RecoverVolumes(store);
      stores.Add(item.Id, store);
    }
    catch
    {
      records.Dispose();
      throw;
    }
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
      // A crash before publishing a new container may have left an unlisted tree. Never reuse its files.
      do { nextId = checked(nextId + 1); }
      while (Path.Exists(PathOf(nextId)) || Path.Exists(Volumes.DirectoryOf(nextId)));
      var item = new ContainerRecord(nextId, name, excluded, settings, permissions ?? ObjectPermissions.Private(session.Principal));
      try
      {
        Open(item, true);
        catalog.Add(item.Id, item);
        names.Add(name, item.Id);
        Save();
      }
      catch
      {
        catalog.Remove(item.Id);
        names.Remove(name);
        dropped.Add(item.Id);
        throw;
      }
      // Once renamed, keep the in-memory catalog consistent even if the directory sync fails.
      FileStreamProvider.SyncDirectory(DataDirectory);
      return item;
    }
  }

  internal void Update(long id, Func<ContainerRecord, ContainerRecord> change)
  {
    lock (gate)
    {
      var before = Get(id);
      catalog[id] = change(before);
      try { Save(); }
      catch { catalog[id] = before; throw; }
      FileStreamProvider.SyncDirectory(DataDirectory);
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
      catalog.Remove(id);
      try { Save(); }
      catch { catalog[id] = item; throw; }
      names.Remove(name);
      stores[id].Delete();
      FileStreamProvider.SyncDirectory(DataDirectory);
      dropped.Add(id);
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

  // Requests and maintenance may use more than one store. Reclaim a dropped store only after all such users leave.
  internal void Enter()
  {
    lock (gate)
      ++active;
  }

  internal void Leave()
  {
    lock (gate)
      if (--active == 0 && dropped.Count > 0)
        Cleanup();
  }

  void Cleanup()
  {
    foreach (var id in dropped.ToArray())
    {
      try
      {
        if (stores.Remove(id, out var store))
          store.Dispose();
        Volumes.DeleteContainer(id);
        if (Directory.Exists(PathOf(id)))
          Directory.Delete(PathOf(id), recursive: true);
        dropped.Remove(id);
      }
      catch (IOException error)
      {
        Logger.LogError($"Cannot reclaim container {id}.", error);
      }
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
    Enter();
    try
    {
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
            if (volume.State != BlobVolumeState.Retired || core.Leases.Keeps(volume.Number) ||
                DateTime.UtcNow.Ticks - volume.RetiredTicks < Options.DownloadLease.Ticks ||
                Environment.TickCount64 - core.OpenedTicks < Options.DownloadLease.TotalMilliseconds)
              continue;
            Volumes.Delete(store.Id, [volume.Number]);
            await core.Volumes.RemoveAsync(volume.Number).ConfigureAwait(false);
          }
          await core.Records.SyncWalAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
          Logger.LogError($"Maintenance of '{store.Name}' failed.", error);
        }
      }
    }
    finally { Leave(); }
  }

  public void Dispose()
  {
    try
    {
      foreach (var store in stores.Values)
        store.Dispose();
      Volumes.Dispose();
    }
    finally { ownership.Dispose(); }
  }
}
