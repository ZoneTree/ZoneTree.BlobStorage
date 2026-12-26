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

  readonly Lock gate = new();
  readonly Dictionary<long, BlobPieceWriter> writes = [];
  readonly Dictionary<Guid, BlobContainerStore> ephemeral = [];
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

  public async ValueTask DisposeAsync()
  {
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
    }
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
