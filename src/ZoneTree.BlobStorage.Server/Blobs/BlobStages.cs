using System.Collections.Concurrent;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobStages : BlobStorePart
{
  readonly BlobWrites Writes;
  readonly ConcurrentDictionary<Guid, BlobLink> Expirations = new();
  internal BlobStages(BlobStoreCore core, BlobWrites writes) : base(core)
  {
    Writes = writes;
    core.BlobChanged += (key, record) => Track(key, record);
  }

  internal static BlobLink NewLink(BlobStorageOptions options, long now) => new(now + options.StageLifetime.Ticks);

  /// <summary>Rebuilds the expiration index on startup and updates it after each change.</summary>
  internal void Track(ReadOnlySpan<byte> key, BlobRecord record)
  {
    if (BlobKeys.KindOf(key) != BlobKeys.Stage)
      return;
    var id = BlobKeys.ParseStage(key);
    if (record?.Link is not { } link)
    {
      Expirations.TryRemove(id, out _);
      return;
    }
    Expirations[id] = link;
  }

  /// <summary>
  /// Tracks a staged blob whose record cannot be read, nor when it expires. It gets a whole
  /// lifetime from now.
  /// </summary>
  internal void TrackDamaged(ReadOnlySpan<byte> key) => Expirations[BlobKeys.ParseStage(key)] = NewLink(Options, DateTime.UtcNow.Ticks);

  /// <summary>Stages a blob from bytes the request carries.</summary>
  internal async Task<BlobStage> StageAsync(BlobUploadOptions options, string checksum, ReadOnlyMemory<byte> content,
      CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable();
    BlobNames.ValidateStage(options);
    var key = BlobKeys.OfStage(Guid.NewGuid());
    var record = await Writes.StoreAsync(key, options, checksum, content, NewLink(Options, DateTime.UtcNow.Ticks), cancellationToken)
        .ConfigureAwait(false);
    return StageOf(record, key);
  }

  /// <summary>The stage of a staged blob's record.</summary>
  internal BlobStage StageOf(BlobRecord record, byte[] key)
  {
    var properties = record.Properties(Name, key);
    return new BlobStage(properties.Reference, properties, new DateTimeOffset(record.Link?.ExpiresTicks ?? 0, TimeSpan.Zero));
  }

  internal async Task ExpireAsync(CancellationToken cancellationToken)
  {
    var now = DateTime.UtcNow.Ticks;
    foreach (var (id, link) in Expirations)
    {
      if (link.HasExpired(now))
        await ReleaseExpiredAsync(id, now, cancellationToken).ConfigureAwait(false);
    }
  }

  async Task ReleaseExpiredAsync(Guid id, long now, CancellationToken cancellationToken)
  {
    var key = BlobKeys.OfStage(id);
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var record = Core.FindReplaced(key, out var exists);
      if (!exists)
      {
        Expirations.TryRemove(id, out _);
        return;
      }
      // One that cannot be read expires when the index says so.
      if (record is { Link: null })
        return;
      if (record?.Link?.HasExpired(now) == false)
      {
        Track(key, record);
        return;
      }
      Core.Apply(new BlobChanges().Delete(key));
      Counts.Deleted();
      Interlocked.Increment(ref Blobs.Work.ExpiredStages);
    }
  }
}
