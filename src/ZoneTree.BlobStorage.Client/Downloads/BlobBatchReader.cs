using System.Buffers.Binary;
using PureGate.Socket.Protocol;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// Reads many blobs a batch at a time. Batches ahead of the caller arrive whole in the background, so the
/// server never waits for a slow caller. Each batch asks for about <see cref="TargetBytes"/>, going by the
/// sizes of the blobs before it, and that bounds what the reader holds. All readers of a client share its
/// <see cref="ZoneTreeBlobClient.BatchesAhead"/>, so many at once do not take all the requests of its connection.
/// </summary>
internal sealed class BlobBatchReader(RemoteBlobContainer container)
{
  const int Depth = 4;
  const int FirstNames = 64;
  const int TargetBytes = 1024 * 1024;
  const int BufferBytes = 256 * 1024;

  /// <summary>What a reply says of a blob. A blob that takes a download of its own has no download here yet.</summary>
  readonly record struct Entry(BlobDownload Download, bool Separate);

  sealed record Reply(ArraySegment<string> Names, List<Entry> Entries, long Bytes);

  internal async IAsyncEnumerable<BlobDownloadItem> ReadAsync(IEnumerable<string> names,
      [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
  {
    using var source = names.GetEnumerator();
    using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var pending = new Queue<(Task<Reply> Reply, bool Ahead)>(Depth);
    var budget = container.Storage.BatchesAhead;
    var size = FirstNames;
    var exhausted = false;
    Reply reply = null;
    var at = 0;
    try
    {
      while (true)
      {
        while (!exhausted && pending.Count < Depth)
        {
          // The batch the caller waits for needs no place. Only those after it do.
          var ahead = pending.Count != 0;
          if (ahead && !budget.Wait(0, CancellationToken.None))
            break;
          ArraySegment<string> batch = default;
          try { batch = Take(source, size); }
          finally
          {
            if (batch.Count == 0 && ahead)
              budget.Release();
          }
          exhausted = batch.Count < size;
          if (batch.Count != 0)
            pending.Enqueue((RequestAsync(batch, ending.Token), ahead));
        }
        if (!pending.TryPeek(out var next))
          yield break;
        await ((Task)next.Reply).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        pending.Dequeue();
        if (next.Ahead)
          budget.Release();
        reply = await next.Reply.ConfigureAwait(false);
        while (true)
        {
          for (at = 0; at < reply.Entries.Count;)
          {
            cancellationToken.ThrowIfCancellationRequested();
            var name = reply.Names[at];
            // Past this point the caller owns the download.
            var entry = reply.Entries[at++];
            yield return new BlobDownloadItem(name, entry.Separate
                ? await DownloadAsync(name, cancellationToken).ConfigureAwait(false) : entry.Download);
          }
          size = (int)Math.Clamp(TargetBytes * (long)reply.Entries.Count / Math.Max(1, reply.Bytes), 1, WireBlobs.MaximumBatchNames);
          if (reply.Entries.Count == reply.Names.Count)
            break;
          // The reply reached its limit before its names ended.
          reply = await RequestAsync(reply.Names[reply.Entries.Count..], ending.Token).ConfigureAwait(false);
        }
      }
    }
    finally
    {
      await ending.CancelAsync().ConfigureAwait(false);
      if (reply != null)
        Dispose(reply.Entries, at);
      foreach (var (unread, ahead) in pending)
      {
        await ((Task)unread).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (unread.IsCompletedSuccessfully)
          Dispose((await unread.ConfigureAwait(false)).Entries, 0);
        if (ahead)
          budget.Release();
      }
    }
  }

  static ArraySegment<string> Take(IEnumerator<string> source, int count)
  {
    var names = new string[count];
    var taken = 0;
    while (taken < count && source.MoveNext())
      names[taken++] = source.Current ?? throw new ArgumentNullException(nameof(names), "A batch download names no blob.");
    return new ArraySegment<string>(names, 0, taken);
  }

  static void Dispose(List<Entry> entries, int from)
  {
    for (var index = from; index < entries.Count; ++index)
      entries[index].Download?.Dispose();
  }

  /// <summary>The blob's own download, or null if it is gone.</summary>
  async Task<BlobDownload> DownloadAsync(string name, CancellationToken cancellationToken)
  {
    try { return await container.DownloadAsync(name, null, cancellationToken).ConfigureAwait(false); }
    catch (BlobNotFoundException) { return null; }
  }

  async Task<Reply> RequestAsync(ArraySegment<string> names, CancellationToken cancellationToken)
  {
    var entries = new List<Entry>(names.Count);
    var buffer = new SharedBuffer(BufferBytes);
    try
    {
      await using var stream = await container.Storage.Peer.OpenStreamAsync(WireBlobs.Service, WireBlobs.DownloadMany,
          new WireMessage<(long Container, ArraySegment<string> Names)>((container.Id, names), static (writer, request) =>
          {
            writer.WriteLong(request.Container);
            writer.WriteStrings(request.Names);
          }), cancellationToken).ConfigureAwait(false);
      var bytes = 0L;
      var (start, end) = (0, 0);
      while (true)
      {
        var read = await stream.ReadAsync(buffer.Memory[end..], cancellationToken).ConfigureAwait(false);
        if (read == 0)
          break;
        bytes += read;
        end += read;
        var needed = sizeof(int);
        while (end - start >= sizeof(int))
        {
          var length = BinaryPrimitives.ReadInt32LittleEndian(buffer.Memory.Span[start..]);
          if (length is <= 0 or > WireBlobs.MaximumEntryBytes || entries.Count == names.Count)
            throw FormatReader.Malformed();
          needed = sizeof(int) + length;
          if (end - start < needed)
            break;
          entries.Add(Read(names[entries.Count], buffer, buffer.Memory.Slice(start + sizeof(int), length)));
          start += needed;
          needed = sizeof(int);
        }
        if (buffer.Memory.Length - start >= needed && end < buffer.Memory.Length)
          continue;
        // Downloads keep the bytes before this entry, so the entry moves to a buffer of its own.
        var larger = new SharedBuffer(Math.Max(BufferBytes, needed));
        buffer.Memory[start..end].CopyTo(larger.Memory);
        buffer.Dispose();
        buffer = larger;
        (start, end) = (0, end - start);
      }
      if (start != end || entries.Count == 0)
        throw new BlobCorruptionException("A batch download ended in the middle of a blob.");
      return new Reply(names, entries, bytes);
    }
    catch (Exception error)
    {
      Dispose(entries, 0);
      if (error is SocketProtocolException protocol)
        throw WireErrors.From(protocol.ErrorCode, protocol.Message);
      throw;
    }
    finally { buffer.Dispose(); }
  }

  Entry Read(string name, SharedBuffer buffer, ReadOnlyMemory<byte> entry)
  {
    var reader = new FormatReader(entry);
    switch (reader.ReadByte())
    {
      case WireBlobs.BatchedMissing:
        reader.EnsureEnd();
        return default;
      case WireBlobs.BatchedSeparately:
        reader.EnsureEnd();
        return new Entry(null, Separate: true);
      case WireBlobs.BatchedBytes:
        var properties = WireBlobs.ReadProperties(ref reader, container.Name, name);
        var bytes = reader.ReadBytes();
        reader.EnsureEnd();
        if (bytes.Length != properties.Size)
          throw new BlobCorruptionException($"The download of blob '{name}' has {bytes.Length} of its {properties.Size} bytes.");
        return new Entry(new BlobDownload(properties, 0, bytes.Length,
            new BlobBytesStream(name, bytes, properties.Checksum, buffer.Share())), Separate: false);
      default:
        throw FormatReader.Malformed();
    }
  }
}
