namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Earlier versions: while the container keeps them, a change that replaces a blob or removes it from its name keeps
/// the version it replaces under a key of its own, in the same change, and a delete or a rename adds a delete marker
/// after it, so the versions of a name read, restore and go one by one. A version keeps its bytes where they are.
/// </summary>
internal sealed class BlobVersions(BlobStoreCore core) : BlobStorePart(core)
{
  /// <summary>Whether the container keeps earlier versions.</summary>
  internal bool Versioning => Core.Settings.Versioning;

  internal Task SetVersioningAsync(bool enabled, CancellationToken cancellationToken)
      => Core.ChangeSettingsAsync(settings => settings with { Versioning = enabled }, cancellationToken);

  /// <summary>
  /// Adds to a change the keeping of a blob's current version as an earlier one, under the key of the time it stops
  /// being current, when the container keeps earlier versions; false if it keeps none, there is no version, or the key
  /// is not a named blob's.
  /// </summary>
  internal bool Keep(BlobChanges changes, byte[] key, BlobRecord current, long now)
  {
    if (current == null || BlobKeys.KindOf(key) != BlobKeys.Blob || !Versioning)
      return false;
    var archived = BlobKeys.OfVersion(BlobKeys.NameOf(key), now, current.WriteId);
    changes.Put(archived, current.MovedTo(key, archived));
    return true;
  }

  /// <summary>
  /// Adds to a change the replacing of the blob under a key with a version: the one there is kept as an earlier version,
  /// under the key of the time it stops being current, while the container keeps them. Every write that replaces a
  /// blob makes this change, and plans it so before it stores its bytes.
  /// </summary>
  internal BlobChanges Replace(BlobChanges changes, byte[] key, BlobRecord existing, BlobRecord stored, long now)
  {
    Keep(changes, key, existing, now);
    return changes.Put(key, stored);
  }

  /// <summary>The change a write plans before it stores its bytes: a version of its values in place of the blob under a key as it is now.</summary>
  internal BlobChanges PlanReplacing(byte[] key, BlobRecordValues values)
  {
    var existing = Core.FindReplaced(key, out _);
    return Replace(new BlobChanges(), key, existing, values.Build(existing), values.Now);
  }

  /// <summary>Adds to a change a delete marker among a blob's earlier versions, newer than a version kept at the same time.</summary>
  internal static void MarkDeleted(BlobChanges changes, string name, long now)
  {
    var marker = BlobRecord.DeleteMarker(now);
    changes.Put(BlobKeys.OfVersion(name, now + 1, marker.WriteId), marker);
  }

  /// <summary>The earlier version of a blob with a version tag, with its key; null if none has it.</summary>
  /// <param name="name">The blob's name.</param>
  /// <param name="versionTag">The tag.</param>
  /// <param name="orDamaged">Whether a version whose record cannot be read comes back without a record, rather than fails.</param>
  /// <exception cref="BlobCorruptionException">The version's record cannot be read.</exception>
  internal (byte[] Key, BlobRecord Record)? Find(string name, string versionTag, bool orDamaged = false)
  {
    if (!BlobRecord.TryParseTag(versionTag, out var writeId))
      return null;
    var versions = BlobKeys.VersionsOf(name);
    using var iterator = Records.CreateIterator();
    iterator.Seek(versions.Lower);
    while (iterator.Next() && versions.Contains(iterator.CurrentKey))
    {
      if (BlobKeys.ParseVersion(iterator.CurrentKey).WriteId != writeId)
        continue;
      var record = orDamaged
          ? Core.TryDecode(iterator.CurrentKey, iterator.CurrentValue, BlobRecord.Decode)
          : Core.Decode(iterator.CurrentKey, iterator.CurrentValue, BlobRecord.Decode);
      return record == null || record.VersionTag == versionTag ? (iterator.CurrentKey.ToArray(), record) : null;
    }
    return null;
  }

  /// <summary>The key of a version of a blob to read: the blob's own for its current version, or an earlier version's.</summary>
  /// <exception cref="BlobNotFoundException">The blob has no version with the tag, or the version is a delete marker.</exception>
  internal byte[] KeyOf(string name, string versionTag)
  {
    ArgumentNullException.ThrowIfNull(name);
    var key = BlobKeys.OfBlob(name);
    // An earlier version reads whatever became of the current one's record.
    if (versionTag == null || Core.FindReplaced(key, out _)?.VersionTag == versionTag)
      return key;
    var found = Find(name, versionTag) ?? throw new BlobNotFoundException($"Blob '{name}' of container '{Name}' has no version '{versionTag}'.");
    return found.Record.IsDeleteMarker
        ? throw new BlobNotFoundException($"Version '{versionTag}' of blob '{name}' of container '{Name}' is a delete marker.")
        : found.Key;
  }

  /// <summary>Reads the properties of a version of a blob: its current one, or an earlier one.</summary>
  /// <exception cref="BlobNotFoundException">The blob has no version with the tag, or the version is a delete marker.</exception>
  internal BlobProperties Head(string name, string versionTag)
  {
    Core.ThrowIfDeleted();
    var key = KeyOf(name, versionTag);
    return (Core.Find(key) ?? throw Core.NotFound(key)).Properties(Name, key);
  }

  /// <summary>
  /// Makes an earlier version of a blob its current one again, if the conditions hold for the blob as it is: the
  /// version it replaces is kept as an earlier one when the container keeps them.
  /// </summary>
  /// <exception cref="BlobNotFoundException">The blob has no earlier version with the tag.</exception>
  /// <exception cref="ArgumentException">The version is a delete marker.</exception>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  internal async Task<BlobProperties> RestoreAsync(string name, string versionTag, BlobConditions conditions, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    var key = BlobKeys.OfBlob(name);
    BlobRecord restored;
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var (archived, version) = Find(name, versionTag)
          ?? throw new BlobNotFoundException($"Blob '{name}' of container '{Name}' has no earlier version '{versionTag}'.");
      if (version.IsDeleteMarker)
        throw new ArgumentException($"Version '{versionTag}' of blob '{name}' is a delete marker, which holds no bytes to restore.", nameof(versionTag));
      var existing = Core.FindReplaced(key, out _);
      BlobStoreCore.Check(conditions, existing, key);
      restored = version.MovedTo(archived, key);
      Core.Apply(Replace(new BlobChanges(), key, existing, restored, DateTime.UtcNow.Ticks).Delete(archived));
    }
    await SyncIfFullAsync().ConfigureAwait(false);
    return restored.Properties(Name, key);
  }

  /// <summary>
  /// Deletes an earlier version of a blob, or a delete marker, for good. Its
  /// bytes go once no download reads them. False if the blob has no earlier version with the tag.
  /// </summary>
  /// <exception cref="ArgumentException">The tag is the blob's current version's, which a delete of the blob removes.</exception>
  internal async Task<bool> DeleteAsync(string name, string versionTag, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    ArgumentNullException.ThrowIfNull(versionTag);
    var key = BlobKeys.OfBlob(name);
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      if (Core.FindReplaced(key, out _)?.VersionTag == versionTag)
        throw new ArgumentException($"Version '{versionTag}' is the current version of blob '{name}': a delete of the blob removes it.", nameof(versionTag));
      if (Find(name, versionTag, orDamaged: true) is not { } found)
        return false;
      Core.Apply(new BlobChanges().Delete(found.Key));
    }
    await SyncIfFullAsync().ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// Replaces the metadata of a version of a blob, its current one or an earlier one. Its bytes, tag and times stay.
  /// False if the blob has no such version, or it is a delete marker.
  /// </summary>
  internal async Task<bool> SetMetadataAsync(string name, string versionTag, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    ArgumentNullException.ThrowIfNull(versionTag);
    BlobNames.ValidateUpload(new BlobUploadOptions { Metadata = metadata });
    var key = BlobKeys.OfBlob(name);
    using (await Records.LockAsync(key, cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var record = Core.FindReplaced(key, out _);
      if (record?.VersionTag != versionTag)
      {
        if (Find(name, versionTag) is not { Record.IsDeleteMarker: false } found)
          return false;
        (key, record) = found;
      }
      Core.Apply(new BlobChanges().Put(key, record with { Metadata = metadata ?? BlobRecord.NoMetadata }));
    }
    await SyncIfFullAsync().ConfigureAwait(false);
    return true;
  }

  // The names a scan finds before it lets go of its iterator, and the versions of a name that go under one lock.
  const int ExpiryBatch = 256;

  /// <summary>
  /// Deletes, for good, the earlier versions and delete markers that the container's retention lets go, as
  /// <see cref="DeleteAsync"/> deletes one. The scan reads the keys of the earlier versions, and the records only of
  /// names that have more versions than they may keep.
  /// </summary>
  internal async Task ExpireAsync(long now, CancellationToken cancellationToken)
  {
    string after = null;
    do
    {
      var names = FindExpired(now, ref after, cancellationToken);
      foreach (var name in names)
      {
        // Writes of the blob get their turn between the batches of a long history.
        while (await ExpireAsync(name, now, cancellationToken).ConfigureAwait(false))
          cancellationToken.ThrowIfCancellationRequested();
      }
    }
    while (after != null);
  }

  /// <summary>The next names that may have versions to let go, after a name; the last of them comes back in it, or null after the last page.</summary>
  List<string> FindExpired(long now, ref string after, CancellationToken cancellationToken)
  {
    var names = new List<string>();
    var last = after;
    after = null;
    if (Core.Settings.Retention is not { } retention || retention is { MaximumVersions: null, MaximumVersionAge: null })
      return names;
    var versions = BlobKeys.VersionsUnder(string.Empty);
    using var iterator = Records.CreateIterator();
    iterator.Seek(last == null ? versions.Lower : BlobKeys.VersionsOf(last).Upper);
    string name = null;
    var count = 0L;
    while (NextUnder(iterator, versions))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var version = BlobKeys.ParseVersion(iterator.CurrentKey);
      if (version.Name != name)
        (name, count) = (version.Name, 0);
      if (!(++count > retention.MaximumVersions) && !IsPast(retention.MaximumVersionAge, version.ArchivedTicks, now))
        continue;
      names.Add(name);
      if (names.Count == ExpiryBatch)
      {
        after = name;
        break;
      }
      iterator.Seek(BlobKeys.VersionsOf(name).Upper);
    }
    return names;
  }

  /// <summary>Deletes the versions of a blob that the retention lets go, up to a batch; whether there may be more.</summary>
  async Task<bool> ExpireAsync(string name, long now, CancellationToken cancellationToken)
  {
    using (await Records.LockAsync(BlobKeys.OfBlob(name), cancellationToken).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      // The rules may have changed since the scan, and the versions too, as when one was restored.
      if (Core.Settings.Retention is not { } retention)
        return false;
      var expired = new List<byte[]>();
      var versions = BlobKeys.VersionsOf(name);
      using (var iterator = Records.CreateIterator())
      {
        iterator.Seek(versions.Lower);
        var kept = 0L;
        while (expired.Count < ExpiryBatch && NextUnder(iterator, versions))
        {
          // The newest come first, so all that follow one that goes are older and go too.
          if (expired.Count != 0 || kept >= retention.MaximumVersions ||
              IsPast(retention.MaximumVersionAge, BlobKeys.ParseVersion(iterator.CurrentKey).ArchivedTicks, now))
            expired.Add(iterator.CurrentKey.ToArray());
          // One that cannot be read restores nothing, so it takes the place of none that can.
          else if (retention.MaximumVersions != null &&
              Core.TryDecode(iterator.CurrentKey, iterator.CurrentValue, BlobRecord.Decode) is { IsDeleteMarker: false })
            ++kept;
        }
      }
      foreach (var key in expired)
      {
        Core.Apply(new BlobChanges().Delete(key));
        Interlocked.Increment(ref Blobs.Work.ExpiredVersions);
      }
      return expired.Count == ExpiryBatch;
    }
  }

  /// <summary>Whether something reached an age by a time, counted from when it was made or archived; false without an age.</summary>
  internal static bool IsPast(TimeSpan? age, long ticks, long now) => age is { } limit && now - limit.Ticks >= ticks;

  /// <summary>
  /// A page of the versions of the blobs whose names start with a prefix, in name order: each name's current version
  /// first, then its earlier ones and delete markers, newest first. The token resumes after the last one listed. Versions
  /// whose records cannot be read are logged and left out.
  /// </summary>
  internal (IReadOnlyList<BlobVersionItem> Items, string Token) List(string prefix, string token, int pageSize)
  {
    Core.ThrowIfDeleted();
    ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1, nameof(pageSize));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, BlobListOptions.MaximumPageSize, nameof(pageSize));
    BlobNames.ValidateListing(prefix);
    prefix ??= string.Empty;
    var (after, afterVersion) = token == null ? (null, null) : ReadToken(token);
    var items = new List<BlobVersionItem>(Math.Min(pageSize, 256));
    using var current = Records.CreateIterator();
    using var earlier = Records.CreateIterator();
    var blobs = BlobKeys.BlobsUnder(prefix);
    var versions = BlobKeys.VersionsUnder(prefix);
    // A page resumes after the name it ended in, at the version it ended at; the current version comes before the earlier ones.
    current.Seek(after == null ? blobs.Lower : BlobKeys.OfBlob(after));
    earlier.Seek(afterVersion ?? (after == null ? versions.Lower : BlobKeys.VersionsOf(after).Lower));
    var hasCurrent = NextUnder(current, blobs);
    var hasEarlier = NextUnder(earlier, versions);
    if (after != null && hasCurrent && BlobKeys.NameOf(current.CurrentKey) == after)
      hasCurrent = NextUnder(current, blobs);
    if (afterVersion != null && hasEarlier && earlier.CurrentKey.SequenceEqual(afterVersion))
      hasEarlier = NextUnder(earlier, versions);
    // The token of the item that fills the page, which no other item needs.
    string last = null;
    while ((hasCurrent || hasEarlier) && items.Count < pageSize)
    {
      // The two scans meet in the order the keys hold the names in: a name's current version comes first.
      if (hasCurrent && (!hasEarlier || BlobKeys.CompareNames(current.CurrentKey, earlier.CurrentKey) <= 0))
      {
        var name = BlobKeys.NameOf(current.CurrentKey);
        if (Core.TryDecode(current.CurrentKey, current.CurrentValue, BlobRecord.Decode) is { } record)
          items.Add(ItemOf(name, record, isCurrent: true));
        if (items.Count == pageSize)
          last = WriteToken(name, null);
        hasCurrent = NextUnder(current, blobs);
      }
      else
      {
        var name = BlobKeys.ParseVersion(earlier.CurrentKey).Name;
        if (Core.TryDecode(earlier.CurrentKey, earlier.CurrentValue, BlobRecord.Decode) is { } record)
          items.Add(ItemOf(name, record, isCurrent: false));
        if (items.Count == pageSize)
          last = WriteToken(name, earlier.CurrentKey.ToArray());
        hasEarlier = NextUnder(earlier, versions);
      }
    }
    return (items, hasCurrent || hasEarlier ? last : null);
  }

  static bool NextUnder(BlobRecords.Cursor iterator, Composite.CompositeKeyRange range)
      => iterator.Next() && range.Contains(iterator.CurrentKey);

  static BlobVersionItem ItemOf(string name, BlobRecord record, bool isCurrent)
      => new(name, record.VersionTag, record.Size, record.ContentType, new DateTimeOffset(record.ModifiedTicks, TimeSpan.Zero), isCurrent,
          record.IsDeleteMarker);

  /// <summary>A token that resumes a listing of versions after a name's current version, or after one of its earlier versions.</summary>
  /// <remarks>The token holds its format, the name, then the earlier version's key, or no bytes after a current version.</remarks>
  static string WriteToken(string name, byte[] versionKey) => Convert.ToBase64String(FormatBytes.Of((name, versionKey), static (writer, token) =>
  {
    writer.WriteByte(TokenFormat);
    writer.WriteString(token.name);
    writer.WriteBytes(token.versionKey);
  }));

  static (string Name, byte[] VersionKey) ReadToken(string token)
  {
    try
    {
      var (name, versionKey) = FormatBytes.Read(Convert.FromBase64String(token), static (ref FormatReader reader) =>
      {
        reader.ReadFormat(TokenFormat, "A continuation token");
        var name = reader.ReadString() ?? throw FormatReader.Malformed();
        return (name, reader.ReadBytes());
      });
      if (versionKey.IsEmpty)
        return (name, null);
      if (!BlobKeys.TryParseVersion(versionKey.Span, out var versionName) || versionName != name)
        throw new FormatException();
      return (name, versionKey.ToArray());
    }
    catch (Exception error) when (error is FormatException or InvalidDataException or ArgumentOutOfRangeException)
    {
      throw new ArgumentException("The continuation token is not one a listing of versions gave.", nameof(token));
    }
  }

  const byte TokenFormat = 1;
}
