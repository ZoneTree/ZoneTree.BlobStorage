using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Hashing;
using System.Security.Cryptography;
using ZoneTree.Composite;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Backs up a database to its location, on request and on its schedule.</summary>
/// <remarks>
/// A backup sends the objects its location does not have, then the manifest that names all it needs. So backups share
/// what did not change, each is complete in itself, and one that is cut off only leaves objects that the next one uses.
/// </remarks>
internal sealed class DatabaseBackups : IDisposable
{
  const int ChunksAtOnce = 8;
  const int PiecesAtOnce = 4;
  // What needs an object is in the manifests. Reading them all costs little up to here, and is worth it once a day after.
  const long CheapManifests = 16L * 1024 * 1024;
  static readonly TimeSpan ExpensiveSweepInterval = TimeSpan.FromDays(1);
  static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
  static readonly TimeSpan LastRetry = TimeSpan.FromHours(1);

  readonly BlobDatabase database;
  readonly BlobBackupOptions options;
  readonly BlobBackupLocation location;
  readonly AsyncGate gate = new();
  readonly CancellationTokenSource closing = new();
  // One run of the server. A copy of its data directory has its storage ID, but runs on its own.
  readonly Guid session = Guid.NewGuid();
  // The records of the containers as the last backup of this run sent them, and the change counts they had.
  Dictionary<long, (long Changes, BackupContainer Container)> known = [];
  // Whether the location can have objects that no backup needs.
  bool hasGarbage = true;
  long lastSweep = -1;

  internal DatabaseBackups(BlobDatabase database, BlobBackupOptions options)
  {
    this.database = database;
    this.options = options ?? new();
    this.options.Validate();
    location = this.options.Location ?? BlobBackupLocation.InDirectory(Path.Combine(database.DataDirectory, "backups"));
  }

  WorkCounts Work => database.Work;

  /// <summary>Ends the backups under way and refuses more.</summary>
  internal void Stop() => closing.Cancel();

  public void Dispose() => closing.Dispose();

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
    switch (request.Action)
    {
      case BackupAction.Create:
        if (request.Name != null)
        {
          BackupNames.ValidatePoint(request.Name);
          if (BackupNames.TryParseAutomatic(request.Name, out _))
            throw new ArgumentException("Backups without a name of their own are named like this. Choose another name.");
        }
        return await CreateAsync(request.Name, request.Option, token).ConfigureAwait(false);
      case BackupAction.Verify when request.Option:
        // A backup under way may count on what this deletes.
        using (await gate.EnterAsync(token).ConfigureAwait(false))
          return await RunAsync(false, async (target, stop) =>
          {
            await ClaimAsync(target, takeOver: false, stop).ConfigureAwait(false);
            return await BackupReader.VerifyAsync(target, request.Name, removeDamaged: true, stop).ConfigureAwait(false);
          }, token).ConfigureAwait(false);
      case BackupAction.Verify:
        return await RunAsync(false, (target, stop) => BackupReader.VerifyAsync(target, request.Name, removeDamaged: false, stop), token).ConfigureAwait(false);
      case BackupAction.Delete:
        BackupNames.ValidatePoint(request.Name);
        using (await gate.EnterAsync(token).ConfigureAwait(false))
          return await RunAsync(false, (target, stop) => DeleteAsync(target, request.Name, stop), token).ConfigureAwait(false);
      default:
        throw new ArgumentOutOfRangeException(nameof(request));
    }
  }

  async Task<BlobBackup> CreateAsync(string name, bool takeOver, CancellationToken token)
  {
    using var held = await gate.EnterAsync(token).ConfigureAwait(false);
    var started = Stopwatch.GetTimestamp();
    try
    {
      var backup = await RunAsync(true, (target, stop) => CreateAsync(target, name, takeOver, stop), token).ConfigureAwait(false);
      var elapsed = Stopwatch.GetElapsedTime(started);
      Interlocked.Exchange(ref Work.LastBackupMilliseconds, (long)elapsed.TotalMilliseconds);
      Interlocked.Increment(ref Work.Backups);
      database.Logger.LogInfo(string.Create(CultureInfo.InvariantCulture,
          $"Backup '{backup.Name}' completed in {elapsed.TotalSeconds:0.0} s. It sent {backup.SentBytes} bytes and restores {backup.Size}."));
      return backup;
    }
    catch
    {
      hasGarbage = true;
      Interlocked.Increment(ref Work.FailedBackups);
      throw;
    }
  }

  /// <summary>Creates backups at the configured interval until the token ends it.</summary>
  internal async Task RunScheduleAsync(CancellationToken token)
  {
    if (options.Interval is not { } interval)
      return;
    var (last, ticks) = database.Metadata.ReadLastBackup();
    var wait = last == location.ToString() ? new DateTime(ticks, DateTimeKind.Utc) + interval - DateTime.UtcNow : TimeSpan.Zero;
    // A clock that was set back must not hold the next backup up.
    var due = Environment.TickCount64 + (long)Math.Clamp(wait.TotalMilliseconds, 0, interval.TotalMilliseconds);
    var retry = FirstRetry;
    while (true)
    {
      while (due - Environment.TickCount64 is var left and > 0)
        await Task.Delay((int)Math.Min(left, int.MaxValue), token).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      var started = Environment.TickCount64;
      try
      {
        await CreateAsync(null, false, token).ConfigureAwait(false);
        due = started + (long)interval.TotalMilliseconds;
        retry = FirstRetry;
      }
      catch (Exception error) when (!token.IsCancellationRequested)
      {
        var delay = retry < interval ? retry : interval;
        database.Logger.LogError($"The scheduled backup to {location} failed. It is tried again in {delay}.", error);
        due = Environment.TickCount64 + (long)delay.TotalMilliseconds;
        retry = retry * 2 < LastRetry ? retry * 2 : LastRetry;
      }
    }
  }

  // The storage that backs up to a location, and its run.
  static byte[] EncodeOwner(Guid store, Guid session)
  {
    var output = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, (store, session), static (writer, owner) =>
    {
      writer.WriteGuid(owner.store);
      writer.WriteGuid(owner.session);
    });
    return output.WrittenSpan.ToArray();
  }

  static async Task<(Guid Store, Guid Session)?> ReadOwnerAsync(IBackupTarget target, CancellationToken token)
  {
    if (await target.ReadAsync(BackupNames.Owner, token).ConfigureAwait(false) is not { } bytes)
      return null;
    var position = 0;
    if (!CheckedRecords.TryRead(bytes, ref position, out var payload) || payload.Length != 32)
      return (Guid.Empty, Guid.Empty);
    var reader = new FormatReader(payload);
    return (reader.ReadGuid(), reader.ReadGuid());
  }

  /// <summary>Makes sure that the location is this storage's, as two that share one would delete each other's objects.</summary>
  async Task ClaimAsync(IBackupTarget target, bool takeOver, CancellationToken token)
  {
    var store = database.Metadata.StoreId;
    var owner = await ReadOwnerAsync(target, token).ConfigureAwait(false);
    if (owner is { } found)
    {
      if (found.Store != store && !takeOver)
        throw new InvalidOperationException($"The backups at {location} are those of another storage. Choose another location, or take this one over.");
      if (found != (store, session))
        await target.WriteAsync(BackupNames.Owner, EncodeOwner(store, session), token).ConfigureAwait(false);
      return;
    }
    if (!takeOver)
    {
      if (!await target.IsEmptyAsync(token).ConfigureAwait(false))
        throw new InvalidOperationException($"The backup location {location} already has other contents. Choose an empty one.");
      // The disk or the share that has the backups may not be mounted. A full backup would then fill the disk below it.
      if (options.Location != null && database.Metadata.ReadLastBackup().Location == location.ToString())
        throw new InvalidOperationException($"The backups of this storage at {location} are gone. Check that the location is mounted, or take it over to start anew.");
    }
    if (!await target.TryCreateAsync(BackupNames.Owner, EncodeOwner(store, session), token).ConfigureAwait(false))
      throw new InvalidOperationException($"Another storage has just started to back up to {location}.");
  }

  async Task CheckOwnerAsync(IBackupTarget target, CancellationToken token)
  {
    if (await ReadOwnerAsync(target, token).ConfigureAwait(false) != (database.Metadata.StoreId, session))
      throw new InvalidOperationException($"Another server took over {location} during the backup.");
  }

  async Task<BlobBackup> CreateAsync(IBackupTarget target, string name, bool takeOver, CancellationToken token)
  {
    // The storage ID must not change once the location has it.
    await database.Metadata.SyncAsync().ConfigureAwait(false);
    await ClaimAsync(target, takeOver, token).ConfigureAwait(false);
    await target.DeleteUnfinishedAsync().ConfigureAwait(false);
    var points = (await BackupReader.PointsAsync(target, token).ConfigureAwait(false)).ToDictionary(static point => point.Name, static point => point.Size);
    var time = DateTimeOffset.UtcNow;
    if (name == null)
      while (points.ContainsKey(name = BackupNames.Automatic(time)))
        time = time.AddMilliseconds(1);
    else if (points.ContainsKey(name))
      throw new InvalidOperationException($"There is a backup '{name}' already.");
    var upload = new BackupUpload(target, new RateLimit(options.MaximumBytesPerSecond), Work);
    await upload.LoadAsync(token).ConfigureAwait(false);
    // What the location lost is read and sent again.
    known = known.Where(pair => pair.Value.Container.ChunkHashes().All(hash => upload.Contains(BackupNames.Chunk(hash.Span)))).ToDictionary();

    using var capture = await CaptureAsync(token).ConfigureAwait(false);
    var containers = await SendRecordsAsync(upload, capture, token).ConfigureAwait(false);
    // Let the merges of the metadata delete what they replaced. The volumes can take much longer.
    capture.ReleaseSnapshot();
    await SendVolumesAsync(upload, capture, containers, token).ConfigureAwait(false);

    var summary = new BlobBackup(name, time, capture.Items.Length, containers.Sum(static container => container.Blobs),
        containers.Sum(static container => container.RecordBytes + container.Volumes.Sum(static volume => volume.Length)), upload.Sent);
    var manifest = new BackupManifest(summary, database.Metadata.StoreId, BlobDatabase.EncodeCatalog(capture.Last, capture.Items), containers);
    var bytes = manifest.Encode();
    // What the manifest names must be on the disk before it is.
    await target.SyncAsync(token).ConfigureAwait(false);
    await CheckOwnerAsync(target, token).ConfigureAwait(false);
    if (!await target.TryCreateAsync(BackupNames.Point(name), bytes, token).ConfigureAwait(false))
      throw new InvalidOperationException($"There is a backup '{name}' already.");
    await target.SyncAsync(token).ConfigureAwait(false);

    points.Add(name, bytes.Length);
    known = containers.Zip(capture.Sources, static (container, source) => (container, source)).ToDictionary(static pair => pair.container.Id,
        static pair => (pair.source.Changes, pair.container with { Volumes = [] }));
    Interlocked.Exchange(ref Work.LastBackup, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    await database.Metadata.PutLastBackupAsync(location.ToString(), time.UtcTicks).ConfigureAwait(false);
    try
    {
      var expired = BackupRetention.Expired(options, points.Keys);
      await target.DeleteAsync([.. expired.Select(BackupNames.Point)], token).ConfigureAwait(false);
      foreach (var point in expired)
        points.Remove(point);
      hasGarbage |= expired.Count != 0;
      await SweepAsync(target, upload, points, force: false, token).ConfigureAwait(false);
    }
    catch (Exception error) when (!token.IsCancellationRequested)
    {
      // The backup is complete. The next one tries again.
      hasGarbage = true;
      database.Logger.LogError($"Backup '{name}' completed, but the space of older backups could not be reclaimed.", error);
    }
    return summary;
  }

  /// <summary>Everything a backup shows, as it was at one moment.</summary>
  sealed class Capture(long last, ContainerRecord[] items, List<BackupSource> sources, IZoneTreeIterator<byte[], byte[]> snapshot) : IDisposable
  {
    internal long Last => last;
    internal ContainerRecord[] Items => items;
    internal List<BackupSource> Sources => sources;

    /// <summary>The records; null if none changed since the last backup.</summary>
    internal IZoneTreeIterator<byte[], byte[]> Snapshot => snapshot;

    internal void ReleaseSnapshot()
    {
      snapshot?.Dispose();
      snapshot = null;
    }

    public void Dispose()
    {
      ReleaseSnapshot();
      foreach (var source in sources)
        source.Dispose();
    }
  }

  async Task<Capture> CaptureAsync(CancellationToken token)
  {
    if (database.Unavailable.Count != 0)
      database.Logger.LogWarning($"The backup leaves out the unavailable containers {string.Join(", ", database.Unavailable)}.");
    List<BackupSource> sources = [];
    IZoneTreeIterator<byte[], byte[]> snapshot = null;
    try
    {
      var (last, items) = await database.FreezeAsync(records =>
      {
        foreach (var item in records)
          if (!item.Excluded)
            sources.Add(new BackupSource(database.Store(item.Id)));
        if (sources.Any(source => !known.TryGetValue(source.Id, out var before) || before.Changes != source.Changes))
          snapshot = database.Metadata.Tree.CreateIterator(IteratorType.Snapshot, contributeToTheBlockCache: false);
        foreach (var source in sources)
          source.Capture();
      }, token).ConfigureAwait(false);
      return new(last, items, sources, snapshot);
    }
    catch
    {
      snapshot?.Dispose();
      foreach (var source in sources)
        source.Dispose();
      throw;
    }
  }

  async Task<BackupContainer[]> SendRecordsAsync(BackupUpload upload, Capture capture, CancellationToken token)
  {
    var containers = new BackupContainer[capture.Sources.Count];
    using var failed = CancellationTokenSource.CreateLinkedTokenSource(token);
    using var slots = new SemaphoreSlim(ChunksAtOnce);
    List<Task> sending = [];
    var rows = new ArrayBufferWriter<byte>(256 * 1024);

    async Task SendAsync(string name, byte[] chunk)
    {
      try
      {
        await upload.SendAsync(name, RecordChunks.Encode(chunk), failed.Token).ConfigureAwait(false);
      }
      catch
      {
        await failed.CancelAsync().ConfigureAwait(false);
        throw;
      }
      finally { slots.Release(); }
    }

    async Task CutAsync(ArrayBufferWriter<byte> hashes)
    {
      var hash = SHA256.HashData(rows.WrittenSpan);
      hashes.Write(hash);
      var name = BackupNames.Chunk(hash);
      if (upload.TryAdd(name))
      {
        await slots.WaitAsync(failed.Token).ConfigureAwait(false);
        var chunk = rows.WrittenSpan.ToArray();
        sending.RemoveAll(static task => task.IsCompletedSuccessfully);
        sending.Add(Task.Run(() => SendAsync(name, chunk), CancellationToken.None));
      }
      rows.ResetWrittenCount();
    }

    try
    {
      for (var i = 0; i < containers.Length; ++i)
      {
        var source = capture.Sources[i];
        if (known.TryGetValue(source.Id, out var before) && before.Changes == source.Changes)
        {
          containers[i] = before.Container;
          continue;
        }
        var snapshot = capture.Snapshot;
        var hashes = new ArrayBufferWriter<byte>();
        var bytes = 0L;
        var prefix = CompositeKey.Create(source.Id);
        snapshot.Seek(prefix);
        while (snapshot.Next() && snapshot.CurrentKey.AsSpan().StartsWith(prefix))
        {
          failed.Token.ThrowIfCancellationRequested();
          var key = snapshot.CurrentKey.AsSpan(prefix.Length);
          // The backup copies the volume bytes that these repeat.
          if (BlobKeys.KindOf(key) == BlobKeys.Recovery)
            continue;
          var start = rows.WrittenCount;
          RecordChunks.AppendRow(rows, key, snapshot.CurrentValue);
          var length = rows.WrittenCount - start;
          bytes += length;
          if (RecordChunks.EndsAfter(key, length, rows.WrittenCount))
            await CutAsync(hashes).ConfigureAwait(false);
        }
        if (rows.WrittenCount != 0)
          await CutAsync(hashes).ConfigureAwait(false);
        containers[i] = new(source.Id, source.Blobs, bytes, hashes.WrittenSpan.ToArray(), []);
      }
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
      // The send that failed says why.
      await Task.WhenAll(sending).ConfigureAwait(false);
      throw;
    }
    finally
    {
      await Task.WhenAll(sending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
    await Task.WhenAll(sending).ConfigureAwait(false);
    return containers;
  }

  async Task SendVolumesAsync(BackupUpload upload, Capture capture, BackupContainer[] containers, CancellationToken token)
  {
    List<(string Path, string Name, VolumePiece Piece)> missing = [];
    for (var i = 0; i < containers.Length; ++i)
    {
      var source = capture.Sources[i];
      List<BackupVolume> volumes = [];
      foreach (var (number, length, reached) in source.Files)
      {
        // Writes from before the snapshot can still fill gaps between the bytes it needs. A piece never changes.
        await source.Store.Core.Writer.SettleAsync(number).WaitAsync(token).ConfigureAwait(false);
        var path = Path.Combine(database.Volumes.DirectoryOf(source.Id), BlobVolume.FileName(number));
        if (Measure(path, length, reached) is not { } file)
          continue;
        var name = BackupNames.Volume(source.Id, number, file.Identity);
        var plan = VolumePieces.Plan(file.Length, upload.PiecesOf(name));
        foreach (var (piece, isStored) in plan)
          if (!isStored)
            missing.Add((path, BackupNames.Piece(name, piece), piece));
        volumes.Add(new(number, file.Identity, file.Length, [.. plan.Select(static item => item.Piece)]));
      }
      containers[i] = containers[i] with { Volumes = [.. volumes] };
    }
    await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = PiecesAtOnce, CancellationToken = token },
        async (item, stop) => await upload.SendAsync(item.Path, item.Name, item.Piece, stop).ConfigureAwait(false)).ConfigureAwait(false);
    foreach (var item in missing)
      upload.TryAdd(item.Name);
  }

  /// <summary>
  /// The bytes to take of a volume, and what tells it from another with its number: a power loss can undo the record of
  /// a new volume, and the next one then takes its number. Null for a volume that has no bytes.
  /// </summary>
  static (long Length, ulong Identity)? Measure(string path, long length, long reached)
  {
    try
    {
      using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      // A write that failed at the end of a volume can leave its file shorter than the volume says.
      length = Math.Min(length, RandomAccess.GetLength(file));
      if (length < reached)
        throw new IOException($"The volume '{path}' is shorter than the blobs in it.");
      var header = new byte[Math.Min(length, BlobVolume.HeaderSize)];
      if (header.Length == 0)
        return null;
      for (var read = 0; read < header.Length;)
        read += RandomAccess.Read(file, header.AsSpan(read), read) is var count and > 0 ? count : throw new EndOfStreamException(path);
      return (length, XxHash3.HashToUInt64(header));
    }
    catch (Exception error) when (reached <= BlobVolume.HeaderSize && error is FileNotFoundException or DirectoryNotFoundException)
    {
      return null;
    }
  }

  async Task<BlobBackup> DeleteAsync(IBackupTarget target, string name, CancellationToken token)
  {
    var points = (await BackupReader.PointsAsync(target, token).ConfigureAwait(false)).ToDictionary(static point => point.Name, static point => point.Size);
    if (!points.Remove(name))
      throw new InvalidOperationException($"There is no backup '{name}'.");
    await ClaimAsync(target, takeOver: false, token).ConfigureAwait(false);
    var deleted = (await BackupReader.ListAsync(target, token).ConfigureAwait(false)).First(backup => backup.Name == name);
    await target.DeleteAsync([BackupNames.Point(name)], token).ConfigureAwait(false);
    hasGarbage = true;
    try
    {
      var contents = new BackupUpload(target, new RateLimit(null), Work);
      await contents.LoadAsync(token).ConfigureAwait(false);
      await SweepAsync(target, contents, points, force: true, token).ConfigureAwait(false);
    }
    catch (InvalidDataException error)
    {
      throw new InvalidDataException($"Backup '{name}' is deleted, but its space cannot be reclaimed while another one is damaged. {error.Message}", error);
    }
    return deleted;
  }

  /// <summary>Deletes the objects that no backup needs: those of deleted backups, and those that a cut-off backup sent in vain.</summary>
  async Task SweepAsync(IBackupTarget target, BackupUpload contents, Dictionary<string, long> points, bool force, CancellationToken token)
  {
    if (!hasGarbage || !force && points.Values.Sum() > CheapManifests && lastSweep >= 0 &&
        Environment.TickCount64 - lastSweep < ExpensiveSweepInterval.TotalMilliseconds)
      return;
    // The manifests that went must not come back after a power loss, once what they need is gone.
    await target.SyncAsync(token).ConfigureAwait(false);
    var unused = contents.Objects.ToHashSet(StringComparer.Ordinal);
    foreach (var point in points.Keys)
      unused.ExceptWith((await BackupReader.LoadAsync(target, point, token).ConfigureAwait(false)).Objects());
    await CheckOwnerAsync(target, token).ConfigureAwait(false);
    await target.DeleteAsync(unused, token).ConfigureAwait(false);
    contents.Remove(unused);
    hasGarbage = false;
    lastSweep = Environment.TickCount64;
  }
}
