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
  internal static byte[] TotalsKey(long id) => CompositeKey.Create(0L, "totals", id);
  internal static byte[] ContainerKey(long id) => CompositeKey.Create(0L, "container", id);
  static byte[] UserKey(string name) => CompositeKey.Create(0L, "user", name);

  readonly FileStream ownership;
  internal IMaintainer Maintainer { get; private set; }
  internal IZoneTree<byte[], byte[]> Tree { get; private set; }
  internal long Last { get; private set; }

  /// <summary>The disk syncs of the journal, which the writers of all containers share.</summary>
  internal FlushCoalescer Syncs { get; set; }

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
    Syncs = new FlushCoalescer(() => Tree.SyncWalAsync().GetAwaiter().GetResult());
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
      var header = BlobDatabase.ReadCatalog(bytes);
      if (header.Items.Count != 0)
        throw new InvalidDataException("Invalid container sequence.");
      metadata.Last = header.Last;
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

  internal void ReadContainers(Action<ContainerRecord> add, Action<long> dropped)
  {
    using var rows = Tree.CreateIterator(IteratorType.NoRefresh);
    rows.Seek(Containers);
    while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(Containers))
    {
      var (id, items) = BlobDatabase.ReadCatalog(rows.CurrentValue);
      if (id <= 0 || id > Last || !rows.CurrentKey.AsSpan().SequenceEqual(ContainerKey(id)) ||
          items.Count > 1 || items.Count == 1 && items[0].Id != id)
        throw new InvalidDataException("Invalid container catalog entry.");
      if (items.Count == 0)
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

  static byte[] EncodeUser(ZoneTreeBlobUser user)
  {
    var buffer = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(buffer, user, static (writer, login) =>
    {
      writer.WriteByte(2);
      writer.WriteString(login.Name);
      writer.WriteBytes(login.Salt.Span);
      writer.WriteVarUInt((ulong)login.Iterations);
      writer.WriteBytes(login.StoredKey.Span);
      writer.WriteBytes(login.ServerKey.Span);
      writer.WriteBool(login.IsAdmin);
      writer.WriteBool(login.CanCreate);
      writer.WriteBool(login.IsDisabled);
    });
    return buffer.WrittenSpan.ToArray();
  }

  internal ZoneTreeBlobUser[] ReadUsers()
  {
    List<ZoneTreeBlobUser> users = [];
    using var rows = Tree.CreateIterator(IteratorType.NoRefresh);
    rows.Seek(Users);
    while (rows.Next() && rows.CurrentKey.AsSpan().StartsWith(Users))
    {
      var position = 0;
      if (!CheckedRecords.TryRead(rows.CurrentValue, ref position, out var payload) || position != rows.CurrentValue.Length)
        throw new InvalidDataException("Damaged login record.");
      var reader = new FormatReader(payload);
      if (reader.ReadByte() != 2)
        throw new InvalidDataException("Unknown login record version.");
      var name = reader.ReadString();
      if (!rows.CurrentKey.AsSpan().SequenceEqual(UserKey(name)))
        throw new InvalidDataException("Login record does not match its key.");
      users.Add(ZoneTreeBlobUser.FromCredential(name, reader.ReadBytes().Span, reader.ReadInt(),
          reader.ReadBytes().Span, reader.ReadBytes().Span, reader.ReadBool(), reader.ReadBool(), reader.ReadBool()));
      reader.EnsureEnd();
    }
    return [.. users];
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
