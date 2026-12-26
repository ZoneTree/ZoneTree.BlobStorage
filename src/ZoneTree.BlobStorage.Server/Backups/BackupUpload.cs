namespace ZoneTree.BlobStorage.Server;

/// <summary>What a backup knows of its location, and what it sent there.</summary>
internal sealed class BackupUpload(IBackupTarget target, RateLimit rate, WorkCounts work)
{
  readonly HashSet<string> objects = new(StringComparer.Ordinal);
  readonly Dictionary<string, Dictionary<long, long>> pieces = new(StringComparer.Ordinal);
  long sent;

  internal IReadOnlyCollection<string> Objects => objects;
  internal long Sent => Interlocked.Read(ref sent);

  internal async Task LoadAsync(CancellationToken token)
  {
    List<string> broken = [];
    await foreach (var item in target.ListAsync(BackupNames.Records, token).ConfigureAwait(false))
      if (BackupNames.IsContent(item.Name))
        objects.Add(item.Name);
    await foreach (var item in target.ListAsync(BackupNames.Volumes, token).ConfigureAwait(false))
    {
      if (!BackupNames.TryParsePiece(item.Name, out var volume, out var piece))
        continue;
      if (item.Size != piece.Length + VolumePieces.TrailerLength)
      {
        broken.Add(item.Name);
        continue;
      }
      objects.Add(item.Name);
      if (!pieces.TryGetValue(volume, out var ends))
        pieces[volume] = ends = [];
      ends[piece.Start] = Math.Max(piece.End, ends.GetValueOrDefault(piece.Start));
    }
    await target.DeleteAsync(broken, token).ConfigureAwait(false);
  }

  internal bool Contains(string name) => objects.Contains(name);

  /// <summary>Counts an object in before it is sent; false if the location has it.</summary>
  internal bool TryAdd(string name) => objects.Add(name);

  internal void Remove(IEnumerable<string> names) => objects.ExceptWith(names);

  internal IReadOnlyDictionary<long, long> PiecesOf(string volume) => pieces.GetValueOrDefault(volume);

  void Count(long bytes)
  {
    Interlocked.Add(ref sent, bytes);
    Interlocked.Add(ref work.BackupBytes, bytes);
  }

  internal async Task SendAsync(string name, ReadOnlyMemory<byte> content, CancellationToken token)
  {
    await rate.WaitAsync(content.Length, token).ConfigureAwait(false);
    await target.WriteAsync(name, content, token).ConfigureAwait(false);
    Count(content.Length);
  }

  internal async Task SendAsync(string path, string name, VolumePiece piece, CancellationToken token)
  {
    using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    var content = new VolumePieces.Source(file, name, piece, rate);
    await using (content.ConfigureAwait(false))
      await target.WriteAsync(name, content, token).ConfigureAwait(false);
    Count(piece.Length + VolumePieces.TrailerLength);
  }
}
