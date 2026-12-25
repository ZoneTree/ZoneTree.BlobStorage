namespace ZoneTree.BlobStorage.Server;

internal sealed class BlobSession(string principal, bool admin, bool canCreate, int maxUploads) : IDisposable
{
  internal string Principal => principal;
  internal bool Admin => admin;
  internal bool CanCreate => canCreate;
  internal bool Visible(ContainerRecord item) => admin || item.Permissions.Of(principal) != BlobPermissions.None;
  internal void Demand(ContainerRecord item, BlobPermissions required)
  {
    if (!admin && (required == BlobPermissions.None ? !Visible(item) : (item.Permissions.Of(principal) & required) != required))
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
    lock (gate)
      if (writes.Remove(id, out var writer))
        writer.Dispose();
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

  public void Dispose()
  {
    lock (gate)
    {
      if (disposed)
        return;
      disposed = true;
      foreach (var writer in writes.Values)
        writer.Dispose();
      foreach (var (id, store) in ephemeral)
        if (!store.IsDeleted)
          store.Uploads.DiscardEndedAsync(id).GetAwaiter().GetResult();
      writes.Clear();
      ephemeral.Clear();
    }
  }
}
