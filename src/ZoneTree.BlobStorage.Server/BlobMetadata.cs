using System.Buffers;
using ZoneTree.AbstractFileStream;
using ZoneTree.Composite;
using ZoneTree.Options;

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
  internal static byte[] ContainerKey(long id) => CompositeKey.Create(0L, "container", id);
  static byte[] UserKey(string name) => CompositeKey.Create(0L, "user", name);

  readonly FileStream ownership;
  IMaintainer maintainer;
  internal IZoneTree<byte[], byte[]> Tree { get; private set; }
  internal long Last { get; private set; }

  internal static ZoneTreeFactory<byte[], byte[]> Factory(string path) =>
      new ZoneTreeFactory<byte[], byte[]>(new MetadataFiles()).SetDataDirectory(path)
          .ConfigureWriteAheadLogOptions(wal => wal.Mode = WriteAheadLogMode.Shared);

  BlobMetadata(string directory)
  {
    ownership = new FileStream(Path.Combine(directory, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  internal static async Task<BlobMetadata> OpenAsync(string directory, bool requireExisting = false)
  {
    if (!OperatingSystem.IsLinux())
      throw new PlatformNotSupportedException("Blob storage requires Linux.");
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
        await CreateAsync(directory, path).ConfigureAwait(false);
      }
      if (new DirectoryInfo(path).LinkTarget != null || File.GetUnixFileMode(path) != PrivateDirectory)
        throw new IOException($"Expected a private metadata directory (0700) at {path}.");
      metadata.Tree = Factory(path).Open();
      metadata.maintainer = metadata.Tree.CreateMaintainer();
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
  static async Task CreateAsync(string directory, string path)
  {
    var pending = Path.Combine(directory, $".metadata-{Guid.NewGuid():N}");
    Directory.CreateDirectory(pending, PrivateDirectory);
    try
    {
      using (var tree = Factory(pending).Create())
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

  internal Task SyncAsync() => Tree.SyncWalAsync();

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
    return Tree.SyncWalAsync();
  }

  internal Task DeleteUserAsync(string name)
  {
    Tree.ForceDelete(UserKey(name));
    return Tree.SyncWalAsync();
  }

  public void Dispose()
  {
    try { maintainer?.Dispose(); }
    finally
    {
      try { Tree?.Dispose(); }
      finally { ownership.Dispose(); }
    }
  }
}
