namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Renames: a blob's record moves to its new name under both names' locks, in one change, and its bytes stay where
/// they are, since its extents keep naming the key they were written for.
/// </summary>
internal sealed class BlobMoves(BlobStoreCore core, BlobVersions versions) : BlobStorePart(core)
{
  /// <summary>
  /// Renames a blob, if the conditions hold for it and the destination's for the blob the new name has, which the
  /// rename replaces, kept as an earlier version while the container keeps them. Returns the blob's properties under its
  /// new name once the rename is durable. The earlier versions of the old name stay under it, and while the container
  /// keeps them, a delete marker follows them there, as a delete's does.
  /// </summary>
  /// <exception cref="BlobNotFoundException">No blob has the name.</exception>
  /// <exception cref="ArgumentException">A name breaks the rules of blob names, or the names are the same.</exception>
  /// <exception cref="BlobConditionFailedException">The conditions do not hold.</exception>
  internal async Task<BlobProperties> RenameAsync(string name, string newName, BlobConditions conditions, BlobConditions destinationConditions,
      CancellationToken cancellationToken)
  {
    Core.ThrowUnlessWritable(name);
    BlobNames.ValidateBlob(newName);
    if (name == newName)
      throw new ArgumentException($"Blob '{name}' renames to the name it has.", nameof(newName));
    var from = BlobKeys.OfBlob(name);
    var to = BlobKeys.OfBlob(newName);
    BlobRecord moved;
    using (await Core.LockAsync(name, newName).ConfigureAwait(false))
    {
      Core.ThrowIfDeleted();
      var record = Core.Find(from) ?? throw Core.NotFound(from);
      BlobStoreCore.Check(conditions, record, from);
      var replaced = Core.FindReplaced(to, out _);
      BlobStoreCore.Check(destinationConditions, replaced, to);
      var now = DateTime.UtcNow.Ticks;
      moved = record.MovedTo(from, to);
      var changes = versions.Replace(new BlobChanges(), to, replaced, moved, now).Delete(from);
      if (versions.Versioning)
        BlobVersions.MarkDeleted(changes, name, now);
      await Core.ApplyAsync(changes).ConfigureAwait(false);
    }
    await Records.SyncWalAsync(cancellationToken).ConfigureAwait(false);
    return moved.Properties(Name, to);
  }
}
