using PureGate.Socket.Transport;

namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobSession(ZoneTreeBlobUser user, int maxUploads, SocketPeer peer = null) : IAsyncDisposable
{
  internal SocketPeer Peer { get; } = peer;
  // Bound in-flight pooled bodies to 64 pieces. AppendPiece has a separate
  // 16-handler lane so queued appends cannot stall the current writer.
  internal SemaphoreSlim BodySlots { get; } = new(64, 64);

  ZoneTreeBlobUser current = user;
  internal string Principal { get; } = user.Name;
  internal ZoneTreeBlobUser User => Volatile.Read(ref current) ?? throw new UnauthorizedAccessException("The session was revoked.");
  internal bool Admin => User.IsAdmin;
  internal bool CanCreate => User.CanCreate;
  internal void DemandBackUp()
  {
    if (User is { IsAdmin: false, CanBackUp: false })
      throw new UnauthorizedAccessException("Backing up the server requires a login with that permission.");
  }
  internal bool IsRevoked => Volatile.Read(ref current) == null;
  internal void Revoke() => Interlocked.Exchange(ref current, null);

  // Disconnect can race a grant update. Never revive a revoked session or
  // attach it to a new login that happens to have the same name.
  internal bool TryUpdate(ZoneTreeBlobUser previous, ZoneTreeBlobUser next) =>
      previous != null && Interlocked.CompareExchange(ref current, next, previous) == previous;

  internal bool Visible(ContainerRecord item) => Admin || item.Permissions.Of(Principal) != BlobPermissions.None;
  internal void Demand(ContainerRecord item, BlobPermissions required)
  {
    if (!Admin && (required == BlobPermissions.None ? !Visible(item) : (item.Permissions.Of(Principal) & required) != required))
      throw new UnauthorizedAccessException($"Permission denied for container '{item.Name}'.");
  }

  internal readonly BlobActivity Activity = new();

  internal bool EndIfIdle()
  {
    lock (gate)
      return writes.Count == 0 && ephemeral.Count == 0 && Activity.EndIfIdle();
  }

  readonly Lock gate = new();
  readonly Dictionary<long, BlobPieceWriter> writes = [];
  readonly Dictionary<Guid, BlobContainerStore> ephemeral = [];
  BackupSnapshot snapshot;
  long next;
  bool disposed;

  internal long Add(BlobPieceWriter writer)
  {
    lock (gate)
    {
      if (disposed || writes.Count >= maxUploads)
      {
        writer.Dispose();
        throw new InvalidOperationException("The connection cannot begin another write.");
      }
      writes.Add(++next, writer);
      return next;
    }
  }

  internal BlobPieceWriter Writer(long id)
  {
    lock (gate)
      return writes.GetValueOrDefault(id) ?? throw new InvalidOperationException("The write ended.");
  }

  internal void EndUpload(long id)
  {
    BlobPieceWriter writer;
    lock (gate)
      writes.Remove(id, out writer);
    writer?.Dispose();
  }

  internal void Hold(BlobContainerStore store, Guid id)
  {
    lock (gate)
    {
      ObjectDisposedException.ThrowIf(disposed, this);
      if (ephemeral.Count >= maxUploads)
        throw new InvalidOperationException("Too many concurrent uploads on this connection.");
      ephemeral.Add(id, store);
    }
  }

  internal void EndEphemeral(Guid id)
  {
    lock (gate)
      ephemeral.Remove(id);
  }

  /// <summary>Holds a snapshot until its client ends it or leaves.</summary>
  internal void Hold(BackupSnapshot taken)
  {
    lock (gate)
      if (!disposed && snapshot == null)
      {
        snapshot = taken;
        return;
      }
    taken.Dispose();
    throw new InvalidOperationException("The connection cannot begin another backup.");
  }

  internal BackupSnapshot Snapshot(Guid id)
  {
    lock (gate)
      return snapshot is { } held && held.Info.Id == id ? held : throw new InvalidOperationException("The backup ended.");
  }

  internal void Release(BackupSnapshot held)
  {
    lock (gate)
      if (snapshot == held)
        snapshot = null;
    held.Dispose();
  }

  public async ValueTask DisposeAsync()
  {
    BackupSnapshot held;
    BlobPieceWriter[] writers;
    KeyValuePair<Guid, BlobContainerStore>[] uploads;
    lock (gate)
    {
      if (disposed)
        return;
      disposed = true;
      writers = [.. writes.Values];
      uploads = [.. ephemeral];
      writes.Clear();
      ephemeral.Clear();
      (held, snapshot) = (snapshot, null);
    }
    held?.Dispose();
    foreach (var writer in writers)
      writer.Dispose();
    foreach (var (id, store) in uploads)
    {
      using var lease = store.TryAcquire();
      if (lease != null)
        await store.Uploads.DiscardEndedAsync(id).ConfigureAwait(false);
    }
  }
}

// A lease can outlive a disconnected peer. Keep only the counter alive, never
// the peer, its credentials or the session's buffers. A successful request is
// active until PureGate returns its reply buffer. No lock on request dispatch.
internal sealed class BlobActivity
{
  int active;
  internal readonly Action Sent;

  // Zero for an idle session that a drain ended, whose counter holds a sentinel.
  internal int Active => Math.Max(0, Volatile.Read(ref active));

  internal BlobActivity() => Sent = End;
  internal void BeginDownload() => Interlocked.Increment(ref active);
  internal void End() => Interlocked.Decrement(ref active);

  internal bool TryBegin(bool draining, string operation)
  {
    if (draining && operation is not (WireBlobs.AppendPiece or WireBlobs.CommitAppend or
        WireBlobs.AbortPieces or WireBlobs.CommitPart or WireBlobs.BeginPart or WireBlobs.PutPart or
        WireBlobs.CompleteUpload or WireBlobs.AbortUpload or WireBlobs.ReadExtent or WireBlobs.DownloadPart or
        WireBlobs.LeaseDownload or WireBlobs.ReleaseDownload))
      return false;
    if (Interlocked.Increment(ref active) > 0)
      return true;
    End();
    return false;
  }

  // The negative sentinel prevents an incoming continuation from reopening an idle session.
  internal bool EndIfIdle() => Interlocked.CompareExchange(ref active, int.MinValue, 0) <= 0;
}
