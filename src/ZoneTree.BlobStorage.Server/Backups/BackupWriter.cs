using System.Buffers;
using System.Security.Cryptography;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Writes the backups of one storage to a location, and deletes those that go. Its caller makes one call at a time.</summary>
/// <remarks>
/// A backup sends the objects its location does not have, then the manifest that names all it needs. So backups share
/// what did not change, each is complete in itself, and one that is cut off only leaves objects that the next one uses.
/// </remarks>
internal sealed class BackupWriter(BlobBackupLocation location, BlobBackupOptions options, IZoneTreeLogger logger, WorkCounts work)
{
  const int ChunksAtOnce = 8;
  const int PiecesAtOnce = 4;
  // What needs an object is in the manifests. Reading them all costs little up to here, and is worth it once a day after.
  const long CheapManifests = 16L * 1024 * 1024;
  static readonly TimeSpan ExpensiveSweepInterval = TimeSpan.FromDays(1);

  // One writer. A copy of a data directory has its storage ID, but writes on its own.
  readonly Guid session = Guid.NewGuid();
  // The records of the containers as the last backup sent them, with the change counts that the run of their server had.
  Guid run;
  Dictionary<long, (long Changes, BackupContainer Container)> known = [];
  // Whether the location can have objects that no backup needs.
  bool hasGarbage = true;
  long lastSweep = -1;

  // The storage whose backups a location has, and the writer of the last one.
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

  /// <summary>Reads the storage whose backups the location has, for a caller that works on them without it.</summary>
  internal async Task<Guid> ReadStoreAsync(IBackupTarget target, CancellationToken token)
      => await ReadOwnerAsync(target, token).ConfigureAwait(false) is { } owner && owner.Store != Guid.Empty ? owner.Store
          : throw new InvalidOperationException($"There are no backups at {location}, or the file that says whose they are is damaged.");

  async Task<(Guid Store, Guid Session)?> CheckAsync(IBackupTarget target, Guid store, bool takeOver, string refusal, CancellationToken token)
  {
    if (await ReadOwnerAsync(target, token).ConfigureAwait(false) is { } found)
      return found.Store == store || takeOver ? found
          : throw new InvalidOperationException($"The backups at {location} are those of another storage. Choose another location, or take this one over.");
    if (takeOver)
      return null;
    if (!await target.IsEmptyAsync(token).ConfigureAwait(false))
      throw new InvalidOperationException($"The backup location {location} already has other contents. Choose an empty one.");
    return refusal == null ? null : throw new InvalidOperationException(refusal);
  }

  /// <summary>Makes sure that the location is this storage's, as two that share one would delete each other's objects.</summary>
  /// <param name="target">The location.</param>
  /// <param name="store">The storage.</param>
  /// <param name="takeOver">Whether to use it no matter whose it is, or that it is empty.</param>
  /// <param name="refusal">Why not to start at an empty location; null to do so.</param>
  /// <param name="token">Stops waiting for the location.</param>
  async Task ClaimAsync(IBackupTarget target, Guid store, bool takeOver, string refusal, CancellationToken token)
  {
    // A location that is refused stays as it is. What holds for it can change until this process has it for itself.
    await CheckAsync(target, store, takeOver, refusal, token).ConfigureAwait(false);
    target.Reserve();
    var owner = await CheckAsync(target, store, takeOver, refusal, token).ConfigureAwait(false);
    if (owner == null)
    {
      if (!await target.TryCreateAsync(BackupNames.Owner, EncodeOwner(store, session), token).ConfigureAwait(false))
        throw new InvalidOperationException($"Another storage has just started to back up to {location}.");
    }
    else if (owner != (store, session))
      await target.WriteAsync(BackupNames.Owner, EncodeOwner(store, session), token).ConfigureAwait(false);
  }

  async Task CheckOwnerAsync(IBackupTarget target, Guid store, CancellationToken token)
  {
    if (await ReadOwnerAsync(target, token).ConfigureAwait(false) != (store, session))
      throw new InvalidOperationException($"Another server took over {location} during the backup.");
  }

  static async Task<Dictionary<string, long>> PointsAsync(IBackupTarget target, CancellationToken token)
      => (await BackupReader.PointsAsync(target, token).ConfigureAwait(false)).ToDictionary(static point => point.Name, static point => point.Size);

  /// <summary>Creates a backup.</summary>
  /// <param name="target">The location.</param>
  /// <param name="origin">The storage to back up.</param>
  /// <param name="name">A name that keeps the backup; null for one after its time.</param>
  /// <param name="takeOver">Whether to use a location that another storage has used, or whose backups are gone.</param>
  /// <param name="refusal">Why not to start at an empty location; null to do so.</param>
  /// <param name="token">Stops the backup.</param>
  internal async Task<BlobBackup> CreateAsync(IBackupTarget target, IBackupOrigin origin, string name, bool takeOver, string refusal, CancellationToken token)
  {
    try
    {
      await ClaimAsync(target, origin.Store, takeOver, refusal, token).ConfigureAwait(false);
      await target.DeleteUnfinishedAsync().ConfigureAwait(false);
      var points = await PointsAsync(target, token).ConfigureAwait(false);
      var time = DateTimeOffset.UtcNow;
      if (name == null)
        while (points.ContainsKey(name = BackupNames.Automatic(time)))
          time = time.AddMilliseconds(1);
      else if (points.ContainsKey(name))
        throw new InvalidOperationException($"There is a backup '{name}' already.");
      var upload = new BackupUpload(target, new RateLimit(options.MaximumBytesPerSecond), work);
      await upload.LoadAsync(token).ConfigureAwait(false);
      // What the location lost is read and sent again.
      known = known.Where(pair => pair.Value.Container.ChunkHashes().All(hash => upload.Contains(BackupNames.Chunk(hash.Span)))).ToDictionary();

      var snapshot = await origin.FreezeAsync(new(run, known.ToDictionary(static pair => pair.Key, static pair => pair.Value.Changes)), token).ConfigureAwait(false);
      BlobBackup summary;
      await using (snapshot.ConfigureAwait(false))
      {
        var containers = await SendRecordsAsync(upload, snapshot, token).ConfigureAwait(false);
        await SendVolumesAsync(upload, snapshot, containers, token).ConfigureAwait(false);
        summary = new BlobBackup(name, time, snapshot.Info.Containers, containers.Sum(static container => container.Blobs),
            containers.Sum(static container => container.RecordBytes + container.Volumes.Sum(static volume => volume.Length)), upload.Sent);
        var bytes = new BackupManifest(summary, origin.Store, snapshot.Info.Catalog, containers).Encode();
        // What the manifest names must be on the disk before it is.
        await target.SyncAsync(token).ConfigureAwait(false);
        await CheckOwnerAsync(target, origin.Store, token).ConfigureAwait(false);
        if (!await target.TryCreateAsync(BackupNames.Point(name), bytes, token).ConfigureAwait(false))
          throw new InvalidOperationException($"There is a backup '{name}' already.");
        await target.SyncAsync(token).ConfigureAwait(false);

        points.Add(name, bytes.Length);
        run = snapshot.Info.Run;
        known = containers.Zip(snapshot.Info.Contents, static (container, source) => (container, source.Changes))
            .ToDictionary(static pair => pair.container.Id, static pair => (pair.Changes, pair.container with { Volumes = [] }));
        await snapshot.CompleteAsync(summary).ConfigureAwait(false);
      }
      await ExpireAsync(target, origin.Store, upload, points, name, token).ConfigureAwait(false);
      return summary;
    }
    catch
    {
      hasGarbage = true;
      throw;
    }
  }

  async Task ExpireAsync(IBackupTarget target, Guid store, BackupUpload upload, Dictionary<string, long> points, string name, CancellationToken token)
  {
    try
    {
      var expired = BackupRetention.Expired(options, points.Keys);
      await target.DeleteAsync([.. expired.Select(BackupNames.Point)], token).ConfigureAwait(false);
      foreach (var point in expired)
        points.Remove(point);
      hasGarbage |= expired.Count != 0;
      await SweepAsync(target, store, upload, points, force: false, token).ConfigureAwait(false);
    }
    catch (Exception error) when (!token.IsCancellationRequested)
    {
      // The backup is complete. The next one tries again.
      hasGarbage = true;
      logger.LogError($"Backup '{name}' completed, but the space of older backups could not be reclaimed.", error);
    }
  }

  async Task<BackupContainer[]> SendRecordsAsync(BackupUpload upload, IBackupSnapshot snapshot, CancellationToken token)
  {
    var contents = snapshot.Info.Contents;
    var containers = new List<BackupContainer>(contents.Length);
    using var failed = CancellationTokenSource.CreateLinkedTokenSource(token);
    using var slots = new SemaphoreSlim(ChunksAtOnce);
    List<Task> sending = [];
    var hashes = new ArrayBufferWriter<byte>();

    async Task SendAsync(string name, RecordStep step)
    {
      try
      {
        await upload.SendAsync(name, step.Content ?? RecordChunks.Encode(step.Rows), failed.Token).ConfigureAwait(false);
      }
      catch
      {
        await failed.CancelAsync().ConfigureAwait(false);
        throw;
      }
      finally { slots.Release(); }
    }

    void AddKnown()
    {
      while (containers.Count < contents.Length && contents[containers.Count] is { IsKnown: true } container)
        containers.Add(known[container.Id].Container);
    }

    try
    {
      AddKnown();
      await foreach (var step in snapshot.ReadRecordsAsync(upload, failed.Token).ConfigureAwait(false))
      {
        failed.Token.ThrowIfCancellationRequested();
        if (step.Hash == null)
        {
          containers.Add(new(step.Container, contents[containers.Count].Blobs, step.Bytes, hashes.WrittenSpan.ToArray(), []));
          hashes.ResetWrittenCount();
          AddKnown();
          continue;
        }
        hashes.Write(step.Hash);
        var name = BackupNames.Chunk(step.Hash);
        if (!upload.TryAdd(name))
          continue;
        if (step.Rows == null && step.Content == null)
          throw new InvalidDataException($"The server left out '{name}', which {location} does not have.");
        await slots.WaitAsync(failed.Token).ConfigureAwait(false);
        sending.RemoveAll(static task => task.IsCompletedSuccessfully);
        sending.Add(Task.Run(() => SendAsync(name, step), CancellationToken.None));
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
    return [.. containers];
  }

  static async Task SendVolumesAsync(BackupUpload upload, IBackupSnapshot snapshot, BackupContainer[] containers, CancellationToken token)
  {
    var volumes = (await snapshot.ReadVolumesAsync(token).ConfigureAwait(false)).ToLookup(static volume => volume.Container);
    List<(SnapshotVolume Volume, VolumePiece Piece)> missing = [];
    for (var i = 0; i < containers.Length; ++i)
      containers[i] = containers[i] with
      {
        Volumes = [.. volumes[containers[i].Id].Select(volume =>
        {
          var plan = VolumePieces.Plan(volume.Length, upload.PiecesOf(BackupNames.Volume(volume.Container, volume.Number, volume.Identity)));
          missing.AddRange(plan.Where(static item => !item.IsStored).Select(item => (volume, item.Piece)));
          return new BackupVolume(volume.Number, volume.Identity, volume.Length, [.. plan.Select(static item => item.Piece)]);
        })]
      };
    await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = PiecesAtOnce, CancellationToken = token }, async (item, stop) =>
    {
      var piece = await snapshot.OpenPieceAsync(item.Volume, item.Piece, stop).ConfigureAwait(false);
      await upload.SendAsync(BackupNames.Piece(item.Volume, item.Piece), piece, stop).ConfigureAwait(false);
    }).ConfigureAwait(false);
    foreach (var (volume, piece) in missing)
      upload.TryAdd(BackupNames.Piece(volume, piece));
  }

  /// <summary>Checks a backup and deletes what is damaged.</summary>
  internal async Task<BlobBackup> RepairAsync(IBackupTarget target, Guid store, string name, CancellationToken token)
  {
    // A backup under way may count on what this deletes.
    await ClaimAsync(target, store, takeOver: false, null, token).ConfigureAwait(false);
    return await BackupReader.VerifyAsync(target, name, removeDamaged: true, token).ConfigureAwait(false);
  }

  internal async Task<BlobBackup> DeleteAsync(IBackupTarget target, Guid store, string name, CancellationToken token)
  {
    if (!(await PointsAsync(target, token).ConfigureAwait(false)).ContainsKey(name))
      throw new InvalidOperationException($"There is no backup '{name}'.");
    await ClaimAsync(target, store, takeOver: false, null, token).ConfigureAwait(false);
    var points = await PointsAsync(target, token).ConfigureAwait(false);
    var deleted = (await BackupReader.ListAsync(target, token).ConfigureAwait(false)).FirstOrDefault(backup => backup.Name == name)
        ?? throw new InvalidOperationException($"There is no backup '{name}'.");
    points.Remove(name);
    await target.DeleteAsync([BackupNames.Point(name)], token).ConfigureAwait(false);
    hasGarbage = true;
    try
    {
      var contents = new BackupUpload(target, new RateLimit(null), work);
      await contents.LoadAsync(token).ConfigureAwait(false);
      await SweepAsync(target, store, contents, points, force: true, token).ConfigureAwait(false);
    }
    catch (InvalidDataException error)
    {
      throw new InvalidDataException($"Backup '{name}' is deleted, but its space cannot be reclaimed while another one is damaged. {error.Message}", error);
    }
    return deleted;
  }

  /// <summary>Deletes the objects that no backup needs: those of deleted backups, and those that a cut-off backup sent in vain.</summary>
  async Task SweepAsync(IBackupTarget target, Guid store, BackupUpload contents, Dictionary<string, long> points, bool force, CancellationToken token)
  {
    if (!hasGarbage || !force && points.Values.Sum() > CheapManifests && lastSweep >= 0 &&
        Environment.TickCount64 - lastSweep < ExpensiveSweepInterval.TotalMilliseconds)
      return;
    // The manifests that went must not come back after a power loss, once what they need is gone.
    await target.SyncAsync(token).ConfigureAwait(false);
    var unused = contents.Objects.ToHashSet(StringComparer.Ordinal);
    foreach (var point in points.Keys)
      unused.ExceptWith((await BackupReader.LoadAsync(target, point, token).ConfigureAwait(false)).Objects());
    await CheckOwnerAsync(target, store, token).ConfigureAwait(false);
    await target.DeleteAsync(unused, token).ConfigureAwait(false);
    contents.Remove(unused);
    hasGarbage = false;
    lastSweep = Environment.TickCount64;
  }
}
