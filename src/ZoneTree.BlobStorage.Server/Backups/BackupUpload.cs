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

  /// <summary>The hashes of the chunks that the location has, one after the other.</summary>
  internal byte[] StoredChunks()
  {
    var names = objects.Where(static name => name.StartsWith(BackupNames.Records, StringComparison.Ordinal)).ToArray();
    var hashes = new byte[names.Length * RecordChunks.HashLength];
    for (var i = 0; i < names.Length; ++i)
      Convert.FromHexString(names[i].AsSpan(names[i].LastIndexOf('/') + 1), hashes.AsSpan(i * RecordChunks.HashLength), out _, out _);
    return hashes;
  }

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

  internal async Task SendAsync(string name, Stream piece, CancellationToken token)
  {
    var content = new Counted(rate.Limit(piece), this);
    await using (content.ConfigureAwait(false))
      await target.WriteAsync(name, content, token).ConfigureAwait(false);
  }

  /// <summary>Counts a piece as it goes, as a large one takes minutes on a slow connection.</summary>
  sealed class Counted(Stream content, BackupUpload upload) : StreamWrapper(content)
  {
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      var read = await Content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
      upload.Count(read);
      return read;
    }
  }
}
