namespace ZoneTree.BlobStorage.Server;

internal readonly record struct BackupObject(string Name, long Size, DateTimeOffset ModifiedAt);

/// <summary>
/// Named objects at a backup location. An object appears whole or not at all, also when the backup or the location stops
/// in the middle of a write.
/// </summary>
internal interface IBackupTarget : IAsyncDisposable
{
  /// <summary>Whether the location holds nothing at all.</summary>
  Task<bool> IsEmptyAsync(CancellationToken token);

  /// <summary>Lists the objects whose names start with a prefix that ends with a slash.</summary>
  IAsyncEnumerable<BackupObject> ListAsync(string prefix, CancellationToken token);

  /// <summary>Opens an object to read; null for none.</summary>
  Task<Stream> OpenAsync(string name, CancellationToken token);

  /// <summary>Writes an object, in place of one there may be.</summary>
  Task WriteAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token);

  /// <summary>Writes a large object as its stream is read. None has the name.</summary>
  Task WriteAsync(string name, Stream content, CancellationToken token);

  /// <summary>Writes an object unless there is one; false then.</summary>
  Task<bool> TryCreateAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token);

  Task DeleteAsync(IReadOnlyCollection<string> names, CancellationToken token);

  /// <summary>Keeps other processes of this machine from writing to the location until this is disposed, where a location can.</summary>
  /// <exception cref="IOException">Another one is writing to it.</exception>
  void Reserve();

  /// <summary>Clears up after a backup that was cut off. Only one that has the location to itself may.</summary>
  Task DeleteUnfinishedAsync();

  /// <summary>Whether an error of a read says that the location holds damaged bytes, and not that it cannot be reached.</summary>
  bool IsDamage(Exception error);

  /// <summary>Waits until the writes completed so far would survive a power loss.</summary>
  Task SyncAsync(CancellationToken token);
}

internal static class BackupTargets
{
  /// <summary>Reads a small object whole; null for none.</summary>
  internal static async Task<byte[]> ReadAsync(this IBackupTarget target, string name, CancellationToken token)
  {
    var stream = await target.OpenAsync(name, token).ConfigureAwait(false);
    if (stream == null)
      return null;
    await using (stream.ConfigureAwait(false))
    {
      using var content = new MemoryStream();
      await stream.CopyToAsync(content, token).ConfigureAwait(false);
      return content.ToArray();
    }
  }
}
