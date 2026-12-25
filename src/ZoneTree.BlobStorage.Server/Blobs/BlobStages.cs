using System.Collections.Concurrent;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobStages : BlobStorePart
{
  readonly BlobWrites Writes;
  readonly ConcurrentDictionary<Guid, BlobLink> Expirations = new();
  internal BlobStages(BlobStoreCore core, BlobWrites writes) : base(core)
  {
    Writes = writes;
    core.BlobChanged += Track;
  }

  internal static BlobLink NewLink(BlobStorageOptions options, long now) => new(now + options.StageLifetime.Ticks);

  /// <summary>Rebuilds the expiration index on startup and updates it after each change.</summary>
  internal void Track(byte[] key, BlobRecord record)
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

  /// <summary>Stages a blob from bytes the request carries, and returns once it is durable.</summary>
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

  async Task<bool> ReleaseLockedAsync(byte[] key)
  {
    await Core.ApplyAsync(new BlobChanges().Delete(key)).ConfigureAwait(false);
    Counts.Deleted();
    return true;
  }

  internal async Task ExpireAsync(CancellationToken cancellationToken)
  {
    var now = DateTime.UtcNow.Ticks;
    foreach (var (id, link) in Expirations)
    {
      if (link.HasExpired(now))
        await ReleaseExpiredAsync(id, now).ConfigureAwait(false);
    }
    await Records.SyncWalAsync(cancellationToken).ConfigureAwait(false);
  }

  async Task<bool> ReleaseExpiredAsync(Guid id, long now)
  {
    var key = BlobKeys.OfStage(id);
    using (await Core.LockKeyAsync(key).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var record = Core.FindReplaced(key, out var exists);
      if (!exists)
      {
        Expirations.TryRemove(id, out _);
        return false;
      }
      // A record that cannot be read stays for whoever looks into it.
      if (record?.Link is not { } link)
        return false;
      if (!link.HasExpired(now))
      {
        Track(key, record);
        return false;
      }
      return await ReleaseLockedAsync(key).ConfigureAwait(false);
    }
  }
}
