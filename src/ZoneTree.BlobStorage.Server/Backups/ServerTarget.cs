using System.Runtime.CompilerServices;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Backups in a container of another server, each object a blob.</summary>
internal sealed class ServerTarget : IBackupTarget
{
  readonly ZoneTreeBlobClient client;
  readonly IBlobContainer container;

  ServerTarget(ZoneTreeBlobClient client, IBlobContainer container) => (this.client, this.container) = (client, container);

  /// <param name="server">The server and the login.</param>
  /// <param name="name">The container.</param>
  /// <param name="create">Creates the container if there is none.</param>
  /// <param name="token">Stops waiting for the connection.</param>
  internal static async Task<ServerTarget> ConnectAsync(ZoneTreeBlobClientOptions server, string name, bool create, CancellationToken token)
  {
    var client = await ZoneTreeBlobClient.ConnectAsync(server, token).ConfigureAwait(false);
    try
    {
      // A server's backups are no part of its own backups, which a container that backs up into itself would be.
      return new(client, create
          ? await client.GetOrCreateContainerAsync(name, new() { ExcludedFromBackups = true }, token).ConfigureAwait(false)
          : await client.GetContainerAsync(name, token).ConfigureAwait(false));
    }
    catch
    {
      await client.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  public async Task<bool> IsEmptyAsync(CancellationToken token)
      => (await container.ListAsync(new() { PageSize = 1 }, token).ConfigureAwait(false)).Blobs.Count == 0;

  public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken token)
  {
    var next = (string)null;
    do
    {
      var page = await container.ListAsync(new() { Prefix = prefix, PageSize = BlobListOptions.MaximumPageSize, ContinuationToken = next }, token)
          .ConfigureAwait(false);
      foreach (var blob in page.Blobs)
        yield return new(blob.Name, blob.Size, blob.LastModified);
      next = page.ContinuationToken;
    }
    while (next != null);
  }

  public async Task<Stream> OpenAsync(string name, CancellationToken token)
  {
    try
    {
      return (await container.DownloadAsync(name, cancellationToken: token).ConfigureAwait(false)).Content;
    }
    catch (BlobNotFoundException)
    {
      return null;
    }
  }

  public Task WriteAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token)
      => container.UploadAsync(name, content, cancellationToken: token);

  // An append sends its pieces as it reads them and holds two of them, where an upload would hold several large parts.
  // It too commits in whole, and leaves nothing behind when its connection ends.
  public Task WriteAsync(string name, Stream content, CancellationToken token)
      => container.AppendAsync(name, content, new() { ExpectedSize = 0 }, token);

  public async Task<bool> TryCreateAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token)
  {
    try
    {
      await container.UploadAsync(name, content, new() { Conditions = new() { IfNoneMatch = "*" } }, token).ConfigureAwait(false);
      return true;
    }
    catch (BlobConditionFailedException)
    {
      return false;
    }
  }

  public Task DeleteAsync(IReadOnlyCollection<string> names, CancellationToken token)
      => names.Count == 0 ? Task.CompletedTask : container.DeleteManyAsync(names, token);

  // The name of the last writer in the location tells of others.
  public void Reserve() { }

  public Task DeleteUnfinishedAsync() => Task.CompletedTask;

  public bool IsDamage(Exception error) => error is BlobCorruptionException;

  public Task SyncAsync(CancellationToken token) => client.SyncWalAsync(token);

  public ValueTask DisposeAsync() => client.DisposeAsync();
}
