using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Another server, which this side backs up over its own connection.</summary>
internal sealed class RemoteOrigin : IBackupOrigin, IAsyncDisposable
{
  // The largest chunk of rows, if no byte of it could be compressed.
  const int MaximumContent = 128 * 1024 * 1024;

  readonly ZoneTreeBlobClient client;
  readonly string server;

  public Guid Store { get; private init; }

  RemoteOrigin(ZoneTreeBlobClient client, string server) => (this.client, this.server) = (client, server);

  internal static async Task<RemoteOrigin> ConnectAsync(ZoneTreeBlobClientOptions options, CancellationToken token)
  {
    var server = BlobBackupLocation.Describe(options);
    var client = await GuardAsync(server, async () => await ZoneTreeBlobClient.ConnectAsync(options, token).ConfigureAwait(false), token).ConfigureAwait(false);
    try
    {
      return new(client, server) { Store = await GuardAsync(server, () => client.Backups.Feed.ReadStoreAsync(token), token).ConfigureAwait(false) };
    }
    catch
    {
      await client.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  // The errors of the server must not read as those of the location that its backup goes to.
  static async Task<T> GuardAsync<T>(string server, Func<Task<T>> read, CancellationToken token)
  {
    try
    {
      return await read().ConfigureAwait(false);
    }
    catch (Exception error) when (!token.IsCancellationRequested && Explain(server, error) is { } explained)
    {
      throw explained;
    }
  }

  static IOException Explain(string server, Exception error)
  {
    if (error is SocketProtocolException protocol)
      error = WireErrors.From(protocol.ErrorCode, protocol.Message);
    return error is IOException or SocketException or AuthenticationException or UnauthorizedAccessException or OperationCanceledException or
        InvalidOperationException or InvalidDataException ? new($"Pulling a backup from {server} failed. {error.Message}", error) : null;
  }

  public async Task<IBackupSnapshot> FreezeAsync(KnownRecords known, CancellationToken token)
  {
    var info = await GuardAsync(server, () => client.Backups.Feed.BeginAsync(known, token), token).ConfigureAwait(false);
    if (info.Contents.Any(container => container.IsKnown && !known.Changes.ContainsKey(container.Id)))
      throw new IOException($"{server} left out the records of a container.");
    return new Snapshot(this, info);
  }

  public ValueTask DisposeAsync() => client.DisposeAsync();

  sealed class Snapshot(RemoteOrigin origin, SnapshotInfo info) : IBackupSnapshot
  {
    bool ended;

    IBackupFeed Feed => origin.client.Backups.Feed;
    public SnapshotInfo Info => info;

    async Task<Stream> OpenAsync(Func<Task<Stream>> open, CancellationToken token)
        => new GuardedStream(await GuardAsync(origin.server, open, token).ConfigureAwait(false), origin.server);

    public async IAsyncEnumerable<RecordStep> ReadRecordsAsync(BackupUpload upload, [EnumeratorCancellation] CancellationToken token)
    {
      var left = new Queue<long>(info.Contents.Where(static container => !container.IsKnown).Select(static container => container.Id));
      if (left.Count == 0)
        yield break;
      var stream = await OpenAsync(() => Feed.OpenRecordsAsync(info.Id, upload.StoredChunks(), token), token).ConfigureAwait(false);
      await using (stream.ConfigureAwait(false))
      {
        var buffered = new BufferedStream(stream, 64 * 1024);
        var kind = new byte[1];
        var numbers = new byte[2 * sizeof(long)];
        while (left.TryPeek(out var container))
        {
          await buffered.ReadExactlyAsync(kind, token).ConfigureAwait(false);
          if (kind[0] == WireBackups.ContainerEnd)
          {
            await buffered.ReadExactlyAsync(numbers, token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadInt64LittleEndian(numbers) != container)
              throw Malformed();
            left.Dequeue();
            yield return new(container, null, Bytes: BinaryPrimitives.ReadInt64LittleEndian(numbers.AsSpan(sizeof(long))));
            continue;
          }
          if (kind[0] is not (WireBackups.StoredChunk or WireBackups.SentChunk))
            throw Malformed();
          var hash = new byte[WireBackups.HashLength];
          await buffered.ReadExactlyAsync(hash, token).ConfigureAwait(false);
          byte[] content = null;
          if (kind[0] == WireBackups.SentChunk)
          {
            await buffered.ReadExactlyAsync(numbers.AsMemory(0, sizeof(long)), token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt64LittleEndian(numbers);
            if (length is <= 0 or > MaximumContent)
              throw Malformed();
            await buffered.ReadExactlyAsync(content = new byte[length], token).ConfigureAwait(false);
            if (!RecordChunks.TryDecode(content, hash, out _))
              throw Malformed();
          }
          yield return new(container, hash, Content: content);
        }
      }
    }

    IOException Malformed() => new($"The records from {origin.server} are damaged.");

    public Task<IReadOnlyList<SnapshotVolume>> ReadVolumesAsync(CancellationToken token)
        => GuardAsync(origin.server, () => Feed.ReadVolumesAsync(info.Id, token), token);

    public async Task<Stream> OpenPieceAsync(SnapshotVolume volume, VolumePiece piece, CancellationToken token)
        => new CheckedPiece(await OpenAsync(() => Feed.OpenPieceAsync(info.Id, volume, piece.Start, piece.End, token), token).ConfigureAwait(false),
            BackupNames.Piece(volume, piece), piece);

    public Task CompleteAsync(BlobBackup backup) => EndAsync(true);

    public async ValueTask DisposeAsync() => await EndAsync(false).ConfigureAwait(false);

    async Task EndAsync(bool completed)
    {
      if (ended)
        return;
      ended = true;
      // The backup is complete or failed by now, whatever the server says. It lets the snapshot go with the connection too.
      using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      try { await Feed.EndAsync(info.Id, completed, patience.Token).ConfigureAwait(false); }
      catch (Exception error) when (error is not OutOfMemoryException) { }
    }
  }

  sealed class GuardedStream(Stream content, string server) : StreamWrapper(content)
  {
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      try
      {
        return await Content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
      }
      catch (Exception error) when (!cancellationToken.IsCancellationRequested && Explain(server, error) is { } explained)
      {
        throw explained;
      }
    }
  }
}
