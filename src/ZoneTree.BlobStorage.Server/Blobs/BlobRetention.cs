using System.Globalization;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// What a container deletes by itself, as the rules say that the catalog records with its settings: blobs past an age,
/// earlier versions past a number or an age, and uploads that nobody goes on with. A container without a rule reads
/// nothing for it.
/// </summary>
internal sealed class BlobRetention(BlobStoreCore core, BlobWrites writes, BlobVersions versions, BlobUploads uploads) : BlobStorePart(core)
{
  // The blobs a scan finds before it lets go of its iterator.
  const int ExpiryBatch = 256;

  internal Task SetAsync(BlobContainerRetention retention, CancellationToken cancellationToken)
  {
    retention?.Validate();
    return Core.ChangeSettingsAsync(settings => settings with { Retention = retention }, cancellationToken);
  }

  /// <summary>Deletes what the rules let go by a time, now for the sweeps.</summary>
  internal async Task ApplyAsync(long now, CancellationToken cancellationToken)
  {
    // The blobs come first, so the rules for versions apply to the ones they become.
    await ExpireBlobsAsync(now, cancellationToken).ConfigureAwait(false);
    await versions.ExpireAsync(now, cancellationToken).ConfigureAwait(false);
    await uploads.ExpireAsync(now, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Deletes the blobs that the container's expiration rules let go, as a delete by name does. The scan of a rule reads
  /// the records under its prefix alone.
  /// </summary>
  async Task ExpireBlobsAsync(long now, CancellationToken cancellationToken)
  {
    if (Core.Settings.Retention is not { Expiration: { Count: > 0 } rules })
      return;
    var total = 0L;
    foreach (var rule in rules)
    {
      byte[] after = null;
      do
      {
        var keys = FindExpired(rule, now, ref after, cancellationToken);
        // The blob may have been written since the scan, and the rules may have changed.
        var deleted = await writes.DeleteWhereAsync(keys, (key, blob) => Expires(BlobKeys.NameOf(key), blob.ModifiedTicks, now),
            cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref Blobs.Work.ExpiredBlobs, deleted);
        total += deleted;
      }
      while (after != null);
    }
    if (total != 0)
      Blobs.Logger.LogInfo(string.Create(CultureInfo.InvariantCulture, $"Expired blobs of container '{Name}': {total}."));
  }

  /// <summary>
  /// The keys of the next blobs that a rule lets go, after a key; the last of them comes back in it, or null after the
  /// last page. Blobs whose records cannot be read are logged and left out.
  /// </summary>
  List<byte[]> FindExpired(BlobExpirationRule rule, long now, ref byte[] after, CancellationToken cancellationToken)
  {
    var keys = new List<byte[]>();
    var last = after;
    after = null;
    var blobs = BlobKeys.BlobsUnder(rule.Prefix);
    using var iterator = Records.CreateIterator();
    iterator.Seek(last ?? blobs.Lower);
    while (iterator.Next() && blobs.Contains(iterator.CurrentKey))
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (last != null && iterator.CurrentKey.SequenceEqual(last) ||
          Core.TryDecode(iterator.CurrentKey, iterator.CurrentValue, static (key, value) => BlobRecord.DecodeItem(BlobKeys.NameOf(key), value))
              is not { } blob || !BlobVersions.IsPast(rule.MaximumAge, blob.LastModified.UtcTicks, now))
        continue;
      keys.Add(iterator.CurrentKey.ToArray());
      if (keys.Count == ExpiryBatch)
      {
        after = keys[^1];
        break;
      }
    }
    return keys;
  }

  /// <summary>Whether the rules as they are now let a blob go.</summary>
  bool Expires(string name, long modifiedTicks, long now)
      => Core.Settings.Retention?.Expiration.Any(rule =>
          name.StartsWith(rule.Prefix, StringComparison.Ordinal) && BlobVersions.IsPast(rule.MaximumAge, modifiedTicks, now)) == true;
}
