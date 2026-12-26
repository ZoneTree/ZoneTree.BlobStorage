using System.Buffers;
using ZoneTree.AbstractFileStream;
using ZoneTree.Composite;
using ZoneTree.Options;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Owns the sole metadata tree, its journal and the exclusive directory lock. Prefix zero
/// holds server records. Positive prefixes belong to containers and are never reused.
/// </summary>
internal sealed class BlobMetadata : IDisposable
{
  internal const string DirectoryName = "metadata";
  const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
  static readonly byte[] Sequence = CompositeKey.Create(0L, "sequence");
  static readonly byte[] Containers = CompositeKey.Create(0L, "container");
  static readonly byte[] Users = CompositeKey.Create(0L, "user");
  static readonly byte[] Totals = CompositeKey.Create(0L, "totals");
  static readonly byte[] Store = CompositeKey.Create(0L, "store");
  static readonly byte[] Backup = CompositeKey.Create(0L, "backup");
  static readonly byte[] Pulled = CompositeKey.Create(0L, "pulled");
  static byte[] PullKey(string location) => CompositeKey.Create(0L, "pull", location);
  internal static byte[] TotalsKey(long id) => CompositeKey.Create(0L, "totals", id);
  internal static byte[] ContainerKey(long id) => CompositeKey.Create(0L, "container", id);
  static byte[] UserKey(string name) => CompositeKey.Create(0L, "user", name);

  readonly FileStream ownership;
  internal IMaintainer Maintainer { get; private set; }
  internal IZoneTree<byte[], byte[]> Tree { get; private set; }
  internal long Last { get; private set; }

  /// <summary>Tells this storage from every other, such as one restored from its backup. The place of its backups knows it by this.</summary>
  internal Guid StoreId { get; private set; }

  /// <summary>The disk syncs of the journal, which the writers of all containers share.</summary>
  internal FlushCoalescer Syncs { get; set; }
  internal FlushCounts Flushes { get; } = new("journal");

  internal static ZoneTreeFactory<byte[], byte[]> Factory(string path, BlobStorageOptions storage = null, IZoneTreeLogger logger = null)
  {
    storage ??= new();
    var journal = storage.WriteAheadLogOptions;
    var factory = new ZoneTreeFactory<byte[], byte[]>(new MetadataFiles())
        .SetMutableSegmentMaxItemCount(storage.MutableSegmentMaxItemCount)
        .SetDiskSegmentMaxItemCount(storage.DiskSegmentMaxItemCount)
        .ConfigureWriteAheadLogOptions(wal =>
        {
          wal.Mode = WriteAheadLogMode.Shared;
          wal.CompressionMethod = journal.CompressionMethod;
          wal.CompressionLevel = journal.CompressionLevel;
          wal.CompressionBlockSize = journal.CompressionBlockSize;
          wal.SharedModeOptions.MaximumChunkSize = journal.MaximumChunkSize;
        });
    factory.Options.DiskSegmentOptions = BlobStorageOptions.CopyOf(storage.DiskSegmentOptions);
    if (logger != null)
      factory.SetLogger(logger);
    if (path != null)
      factory.SetDataDirectory(path);
    return factory;
  }

  BlobMetadata(string directory)
  {
    ownership = new FileStream(Path.Combine(directory, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    Syncs = new FlushCoalescer(() => Tree.SyncWalAsync().GetAwaiter().GetResult(), Flushes);
  }

  internal static async Task<BlobMetadata> OpenAsync(string directory, bool requireExisting = false,
      BlobStorageOptions storage = null, IZoneTreeLogger logger = null)
  {
    if (!OperatingSystem.IsLinux())
      throw new PlatformNotSupportedException("Blob storage requires Linux.");
    storage ??= new();
    storage.Validate();
    if (!requireExisting)
      Directory.CreateDirectory(directory);
    var metadata = new BlobMetadata(directory);
    try
    {
      var path = Path.Combine(directory, DirectoryName);
      if (!Directory.Exists(path))
      {
        if (requireExisting || Directory.EnumerateFileSystemEntries(directory).Any(entry => Path.GetFileName(entry) != "server.lock"))
          throw new InvalidDataException("Missing shared blob metadata. Initialize in an empty directory or restore a compatible backup.");
        await CreateAsync(directory, path, storage, logger).ConfigureAwait(false);
      }
      if (new DirectoryInfo(path).LinkTarget != null || File.GetUnixFileMode(path) != PrivateDirectory)
        throw new IOException($"Expected a private metadata directory (0700) at {path}.");
      metadata.Tree = Factory(path, storage, logger).Open();
      metadata.Maintainer = metadata.Tree.CreateMaintainer();
      storage.MaintainerOptions.Apply(metadata.Maintainer);
      if (!metadata.Tree.TryGet(Sequence, out var bytes))
        throw new InvalidDataException("Missing container sequence.");
      if (TryReadCatalog(bytes, out var last, out var items) && items.Count == 0)
        metadata.Last = last;
      else
        metadata.RebuildSequence(logger);
      metadata.ReadStoreId(logger);
      return metadata;
    }
    catch
    {
      metadata.Dispose();
      throw;
    }
  }

  // The sequence must be durable before a new tree is discoverable on restart.
  [System.Runtime.Versioning.SupportedOSPlatform("linux")]
  static async Task CreateAsync(string directory, string path, BlobStorageOptions storage, IZoneTreeLogger logger)
  {
    var pending = Path.Combine(directory, $".metadata-{Guid.NewGuid():N}");
    Directory.CreateDirectory(pending, PrivateDirectory);
    try
    {
      using (var tree = Factory(pending, storage, logger).Create())
      {
        tree.Upsert(Sequence, BlobDatabase.EncodeCatalog(0, []));
        tree.Upsert(Store, EncodeStoreId(Guid.NewGuid()));
        await tree.SyncWalAsync().ConfigureAwait(false);
      }
      var files = new LocalFileStreamProvider();
      files.SyncDirectory(pending);
      Directory.Move(pending, path);
      files.SyncDirectory(directory);
    }
    finally
    {
      if (Directory.Exists(pending))
        Directory.Delete(pending, true);
    }
  }

  static bool TryReadCatalog(byte[] bytes, out long last, out List<ContainerRecord> items)
  {
    try
    {
      (last, items) = BlobDatabase.ReadCatalog(bytes);
      return true;
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
    {
      (last, items) = (0, null);
      return false;
    }
  }

  // Every container that has records or volumes has an entry, whose key alone gives its ID.
  void RebuildSequence(IZoneTreeLogger logger)
  {
    using (var rows = Tree.CreateIterator(IteratorType.NoRefresh))
    {
      rows.Seek(Containers);
      while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(Containers))
        Last = Math.Max(Last, CompositeKey.Get<long>(rows.CurrentKey, 2));
    }
    Tree.Upsert(Sequence, BlobDatabase.EncodeCatalog(Last, []));
    logger?.LogError($"The container sequence was damaged. It continues after container {Last}.");
  }

  static byte[] EncodeStoreId(Guid id)
  {
    var buffer = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(buffer, id, static (writer, value) => writer.WriteGuid(value));
    return buffer.WrittenSpan.ToArray();
  }

  void ReadStoreId(IZoneTreeLogger logger)
  {
    var position = 0;
    if (Tree.TryGet(Store, out var bytes) && CheckedRecords.TryRead(bytes, ref position, out var payload) && payload.Length == 16)
    {
      StoreId = new FormatReader(payload).ReadGuid();
      return;
    }
    StoreId = Guid.NewGuid();
    Tree.Upsert(Store, EncodeStoreId(StoreId));
    logger?.LogError("The storage ID was damaged. The storage has a new one, so its next backup has to take over the place of the earlier ones.");
  }

  /// <summary>Where the last backup went, and when it completed; null and zero for none.</summary>
  internal (string Location, long Ticks) ReadLastBackup() => ReadLast(Backup);

  /// <summary>When a client last completed a backup it pulled from here; zero for never.</summary>
  internal long ReadLastPulled() => ReadLast(Pulled).Ticks;

  /// <summary>When this server last completed a backup of another one to a location; zero for never.</summary>
  internal long ReadLastPull(string location) => ReadLast(PullKey(location)).Ticks;

  internal Task PutLastBackupAsync(string location, long ticks) => PutLastAsync(Backup, location, ticks);
  internal Task PutLastPulledAsync(long ticks) => PutLastAsync(Pulled, null, ticks);
  internal Task PutLastPullAsync(string location, long ticks) => PutLastAsync(PullKey(location), location, ticks);

  (string Location, long Ticks) ReadLast(byte[] key)
  {
    var position = 0;
    if (!Tree.TryGet(key, out var bytes) || !CheckedRecords.TryRead(bytes, ref position, out var payload))
      return default;
    var reader = new FormatReader(payload);
    return (reader.ReadString(), reader.ReadLong());
  }

  Task PutLastAsync(byte[] key, string location, long ticks)
  {
    var buffer = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(buffer, (location, ticks), static (writer, last) =>
    {
      writer.WriteString(last.location);
      writer.WriteLong(last.ticks);
    });
    Tree.Upsert(key, buffer.WrittenSpan.ToArray());
    return SyncAsync();
  }

  /// <summary>Reads the catalog: the containers, the IDs of those dropped but not reclaimed yet, and those of damaged entries.</summary>
  internal void ReadContainers(Action<ContainerRecord> add, Action<long> dropped, Action<long> damaged)
  {
    using var rows = Tree.CreateIterator(IteratorType.NoRefresh);
    rows.Seek(Containers);
    while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(Containers))
    {
      var id = CompositeKey.Get<long>(rows.CurrentKey, 2);
      // A new container never takes the ID of one there is.
      Last = Math.Max(Last, id);
      if (!TryReadCatalog(rows.CurrentValue, out var named, out var items) || named != id ||
          items.Count > 1 || items.Count == 1 && items[0].Id != id)
        damaged(id);
      else if (items.Count == 0)
        dropped(id);
      else
        add(items[0]);
    }
  }

  /// <summary>
  /// Takes the totals a clean shutdown saved, by the IDs of their containers. They go from the disk before any record can
  /// change, so a start after a crash never finds totals from before its last changes.
  /// </summary>
  internal async Task<Dictionary<long, byte[]>> TakeTotalsAsync()
  {
    var saved = new Dictionary<long, byte[]>();
    using (var rows = Tree.CreateIterator(IteratorType.NoRefresh))
    {
      rows.Seek(Totals);
      while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(Totals))
        saved.Add(CompositeKey.Get<long>(rows.CurrentKey, 2), rows.CurrentValue);
    }
    if (saved.Count == 0)
      return saved;
    foreach (var id in saved.Keys)
      Tree.ForceDelete(TotalsKey(id));
    await SyncAsync().ConfigureAwait(false);
    return saved;
  }

  internal void PutTotals(long id, BlobTotals totals) => Tree.Upsert(TotalsKey(id), totals.Encode());

  internal void Advance(long id)
  {
    if (id <= Last)
      throw new InvalidDataException("Container IDs must increase.");
    Tree.Upsert(Sequence, BlobDatabase.EncodeCatalog(id, []));
    Last = id;
  }

  internal void Put(ContainerRecord item) =>
      Tree.Upsert(ContainerKey(item.Id), BlobDatabase.EncodeCatalog(item.Id, [item]));

  // The empty entry records a pending deletion until every key and volume is gone.
  internal void Drop(long id) => Tree.Upsert(ContainerKey(id), BlobDatabase.EncodeCatalog(id, []));

  internal Task ReclaimAsync(long id)
  {
    var prefix = CompositeKey.Create(id);
    using var rows = Tree.CreateIterator(IteratorType.NoRefresh, contributeToTheBlockCache: false);
    rows.Seek(prefix);
    while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(prefix))
      Tree.ForceDelete(rows.CurrentKey);
    Tree.ForceDelete(ContainerKey(id));
    return SyncAsync();
  }

  /// <summary>Makes the writes completed before the call durable, in one disk sync with those of concurrent callers.</summary>
  /// <remarks>
  /// The tree syncs on the calling thread and blocks the threads of the callers that wait for it. So only the
  /// coalescer calls it, and many writers wait without a thread each.
  /// A caller cannot give up waiting: its write is already stored, and the tree must outlive the sync.
  /// </remarks>
  internal Task SyncAsync() => Syncs.FlushAsync(0);

  const byte PasswordLogin = 2;
  const byte CertificateLogin = 3;

  static byte[] EncodeUser(ZoneTreeBlobUser user)
  {
    var buffer = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(buffer, user, static (writer, login) =>
    {
      writer.WriteByte(login.IsCertificateOnly ? CertificateLogin : PasswordLogin);
      writer.WriteString(login.Name);
      if (!login.IsCertificateOnly)
      {
        writer.WriteBytes(login.Salt.Span);
        writer.WriteVarUInt((ulong)login.Iterations);
        writer.WriteBytes(login.StoredKey.Span);
        writer.WriteBytes(login.ServerKey.Span);
      }
      writer.WriteBool(login.IsAdmin);
      writer.WriteBool(login.CanCreate);
      writer.WriteBool(login.CanBackUp);
      writer.WriteBool(login.IsDisabled);
    });
    return buffer.WrittenSpan.ToArray();
  }

  /// <summary>Reads the persisted logins.</summary>
  /// <param name="damaged">Takes the name of each login whose record cannot be read, which the result leaves out.</param>
  internal ZoneTreeBlobUser[] ReadUsers(Action<string> damaged = null)
  {
    List<ZoneTreeBlobUser> users = [];
    using var rows = Tree.CreateIterator(IteratorType.NoRefresh);
    rows.Seek(Users);
    while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(Users))
    {
      var name = CompositeKey.Get<string>(rows.CurrentKey, 2);
      try
      {
        users.Add(DecodeUser(name, rows.CurrentValue));
      }
      catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
      {
        damaged?.Invoke(name);
      }
    }
    return [.. users];
  }

  static ZoneTreeBlobUser DecodeUser(string name, byte[] value)
  {
    var position = 0;
    if (!CheckedRecords.TryRead(value, ref position, out var payload) || position != value.Length)
      throw new InvalidDataException("Damaged login record.");
    var reader = new FormatReader(payload);
    var kind = reader.ReadByte();
    if (kind is not (PasswordLogin or CertificateLogin))
      throw new InvalidDataException("Unknown login record kind.");
    if (reader.ReadString() != name)
      throw new InvalidDataException("Login record does not match its key.");
    var user = kind == CertificateLogin
        ? new ZoneTreeBlobUser(name, null, reader.ReadBool(), reader.ReadBool(), reader.ReadBool(), reader.ReadBool())
        : ZoneTreeBlobUser.FromCredential(name, reader.ReadBytes().Span, reader.ReadInt(), reader.ReadBytes().Span, reader.ReadBytes().Span,
            isAdmin: reader.ReadBool(), canCreate: reader.ReadBool(), canBackUp: reader.ReadBool(), isDisabled: reader.ReadBool());
    reader.EnsureEnd();
    return user;
  }

  internal Task SetUserAsync(ZoneTreeBlobUser user)
  {
    Tree.Upsert(UserKey(user.Name), EncodeUser(user));
    return SyncAsync();
  }

  internal Task DeleteUserAsync(string name)
  {
    Tree.ForceDelete(UserKey(name));
    return SyncAsync();
  }

  public void Dispose()
  {
    try { Maintainer?.Dispose(); }
    finally
    {
      try { Tree?.Dispose(); }
      finally { ownership.Dispose(); }
    }
  }
}
