using System.Collections.Concurrent;
using System.Globalization;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

internal sealed class LocalVolumes : IDisposable
{
  readonly BlobDatabase Database;
  readonly ConcurrentDictionary<(long Container, long Number), Lazy<BlobVolume>> OpenVolumes = new();
  long bytesWritten;
  long bytesRead;
  volatile bool closed;

  internal LocalVolumes(BlobDatabase database) => Database = database;

  internal string Directory => Path.Combine(Database.DataDirectory, "blobs");

  internal string DirectoryOf(long container) => Path.Combine(Directory, container.ToString(CultureInfo.InvariantCulture));

  string PathOf(long container, long number) => Path.Combine(DirectoryOf(container), BlobVolume.FileName(number));

  /// <summary>The bytes of a volume's file as they are on disk; zero for none.</summary>
  internal long FileLength(long container, long number) => new FileInfo(PathOf(container, number)) is { Exists: true } file ? file.Length : 0;

  /// <summary>The flushes of every volume.</summary>
  internal FlushCounts Flushes { get; } = new("volume");

  internal long BytesWritten => Interlocked.Read(ref bytesWritten);

  internal long BytesRead => Interlocked.Read(ref bytesRead);

  internal void CountRead(long count) => Interlocked.Add(ref bytesRead, count);

  internal BlobVolume Find(long container, long number)
  {
    ObjectDisposedException.ThrowIf(closed, this);
    if (!OpenVolumes.TryGetValue((container, number), out var opening) && (opening = Opening(container, number)) == null)
      return null;
    try
    {
      return Resolve(container, number, opening);
    }
    catch (FileNotFoundException)
    {
      return null;
    }
  }

  // The lambdas of these two stay out of the methods every read and write calls, which would allocate their closures.
  Lazy<BlobVolume> Opening(long container, long number)
  {
    var path = PathOf(container, number);
    return Database.FileStreamProvider.FileExists(path)
        ? OpenVolumes.GetOrAdd((container, number), new Lazy<BlobVolume>(
            () => BlobVolume.Open(Database.FileStreamProvider, path, container, number, Database.Logger, OnDeleted, Flushes)))
        : null;
  }

  BlobVolume Create(long container, long number, long size)
      => Resolve(container, number, OpenVolumes.GetOrAdd((container, number), new Lazy<BlobVolume>(
          () => BlobVolume.Create(Database.FileStreamProvider, DirectoryOf(container), container, number, size, OnDeleted, Flushes))));

  // Open and create compete for the same entry. Only its winning factory runs.
  BlobVolume Resolve(long container, long number, Lazy<BlobVolume> opening)
  {
    try
    {
      return opening.Value;
    }
    catch
    {
      OpenVolumes.TryRemove(new KeyValuePair<(long, long), Lazy<BlobVolume>>((container, number), opening));
      throw;
    }
  }

  // Called by the container's writer before it issues the first reservation.
  internal void EnsureDirectory(long container)
  {
    var directory = DirectoryOf(container);
    var files = Database.FileStreamProvider;
    if (files.DirectoryExists(directory))
      return;
    files.CreateDirectory(directory);
    files.SyncDirectory(Directory);
    files.SyncDirectory(Path.GetDirectoryName(Directory));
  }

  /// <summary>Writes an extent of a volume at the place its writer reserved, creating the copy first.</summary>
  internal async Task WriteAsync(long container, long number, long size, long offset, ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> payload,
      bool batched, CancellationToken cancellationToken)
  {
    var volume = Find(container, number) ?? Create(container, number, size);
    // In full mode a write waits for the WAL to reach the disk. A copy there saves a single write the wait for the
    // volume as well. The extents of a batch share that wait, which costs less than syncing a copy of each.
    var recovery = batched && Database.Options.Synchronous == SynchronousMode.Full ? null : Database.Recovery;
    await volume.WriteAsync(offset, header, payload, cancellationToken, recovery).ConfigureAwait(false);
    Interlocked.Add(ref bytesWritten, payload.Length);
  }

  internal long Seal(long container, long number, long end) => Required(container, number).Seal(end);

  BlobVolume Required(long container, long number)
      => Find(container, number)
          ?? throw new InvalidOperationException($"Missing volume {number} of container {container}.");

  internal async Task<int> ReadAsync(long container, long number, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
  {
    var volume = Required(container, number);
    if (!volume.TryAcquire())
      throw new InvalidOperationException($"The copy of volume {number} of container {container} is being deleted.");
    try
    {
      var read = await volume.ReadAsync(offset, buffer, cancellationToken).ConfigureAwait(false);
      Interlocked.Add(ref bytesRead, read);
      return read;
    }
    finally
    {
      volume.Release();
    }
  }

  /// <summary>Deletes copies once no read leases them.</summary>
  internal void Delete(long container, IEnumerable<long> numbers)
  {
    foreach (var number in numbers)
    {
      var volume = Find(container, number);
      volume?.DeleteWhenReleased();
    }
  }

  void OnDeleted(BlobVolume volume)
  {
    try
    {
      if (Database.FileStreamProvider.FileExists(volume.Path))
        Database.FileStreamProvider.DeleteFile(volume.Path);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
      Database.Logger.LogError($"Deleting the file of volume {volume.Number} of the container with id {volume.ContainerId} failed.", error);
    }
    finally
    {
      OpenVolumes.TryRemove((volume.ContainerId, volume.Number), out _);
    }
  }

  IReadOnlyList<long> Containers()
  {
    var files = Database.FileStreamProvider;
    if (!files.DirectoryExists(Directory))
      return [];
    var containers = new List<long>();
    foreach (var path in files.GetDirectories(Directory))
    {
      if (long.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        containers.Add(id);
    }
    return containers;
  }

  internal IReadOnlyList<long> Kept(long container)
  {
    var files = Database.FileStreamProvider;
    var directory = DirectoryOf(container);
    if (!files.DirectoryExists(directory))
      return [];
    var numbers = new List<long>();
    foreach (var path in files.GetFiles(directory))
    {
      if (BlobVolume.TryParseNumber(path, out var number))
        numbers.Add(number);
    }
    return numbers;
  }

  internal long StoredBytes()
  {
    var bytes = 0L;
    foreach (var container in Containers())
    {
      // Counting bytes must never reopen a file whose owner is being reclaimed.
      try
      {
        foreach (var number in Kept(container))
        {
          if (OpenVolumes.TryGetValue((container, number), out var open) && open.IsValueCreated)
            bytes += open.Value.Length;
          else if (new FileInfo(PathOf(container, number)) is { Exists: true } file)
            bytes += file.Length;
        }
      }
      catch (DirectoryNotFoundException)
      {
        // The container was reclaimed during enumeration.
      }
    }
    return bytes;
  }

  /// <summary>
  /// Deletes every copy of a container's volumes, for a container that was deleted. A copy that a read still uses goes
  /// once the read is done.
  /// </summary>
  /// <exception cref="IOException">The container's directory could not be deleted yet, as while a read holds a copy open.</exception>
  internal void DeleteContainer(long container)
  {
    foreach (var key in OpenVolumes.Keys.Where(key => key.Container == container).ToArray())
    {
      if (OpenVolumes.TryRemove(key, out var copy) && copy.IsValueCreated)
        copy.Value.DeleteWhenReleased();
    }
    if (Database.FileStreamProvider.DirectoryExists(DirectoryOf(container)) && !OpenVolumes.Keys.Any(key => key.Container == container))
      System.IO.Directory.Delete(DirectoryOf(container), true);
  }

  public void Dispose()
  {
    closed = true;
    foreach (var key in OpenVolumes.Keys)
    {
      if (OpenVolumes.TryRemove(key, out var copy) && copy.IsValueCreated)
        copy.Value.Close();
    }
  }
}
