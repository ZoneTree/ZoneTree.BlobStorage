using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class RemoteBlobWriter(RemoteBlobContainer container)
{
  const int PieceBytes = WireBlobs.MaximumPieceBytes;
  // The parts of a large blob: their size, how many go at once, and how many of them a stream fills in memory before
  // the rest go one at a time as they are read, each as large as a part of a blob this large needs.
  const int PartBytes = 16 * 1024 * 1024;
  const int PartsAtOnce = 8;
  const int BufferedParts = 2000;
  const long StreamedPartBytes = 1024L * 1024 * 1024;

  /// <summary>Begins an upload in parts of a blob, or of a staged blob for a null name.</summary>
  internal async Task<RemoteBlobUpload> BeginUploadAsync(string name, BlobUploadOptions options, bool ephemeral, CancellationToken cancellationToken)
      => new(container, await container.CallAsync(WireBlobCalls.BeginUpload, (name, options, ephemeral), cancellationToken).ConfigureAwait(false));

  /// <summary>
  /// Writes a blob from bytes, or a staged blob for a null name: in one request when it fits, else as an upload in
  /// parts, several at once, which the client's connection ends if it closes first.
  /// </summary>
  internal Task<(BlobProperties Properties, long ExpiresTicks)> WriteAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions options,
      CancellationToken cancellationToken)
      => content.Length <= PieceBytes
          ? PutAsync(name, content, options, cancellationToken)
          : WriteInPartsAsync(name, content, options, cancellationToken);

  async Task<(BlobProperties Properties, long ExpiresTicks)> WriteInPartsAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions options,
      CancellationToken cancellationToken)
  {
    var partBytes = (int)Math.Max(PartBytes, (content.Length + BlobLimits.MaximumParts - 1) / BlobLimits.MaximumParts);
    var upload = await BeginUploadAsync(name, options, ephemeral: true, cancellationToken).ConfigureAwait(false);
    try
    {
      var parts = (content.Length + partBytes - 1) / partBytes;
      await Parallel.ForEachAsync(Enumerable.Range(1, parts), new ParallelOptions
      {
        MaxDegreeOfParallelism = PartsAtOnce,
        CancellationToken = cancellationToken
      }, async (number, token) =>
      {
        var start = (number - 1) * partBytes;
        await upload.UploadPartAsync(number, content.Slice(start, Math.Min(partBytes, content.Length - start)), token).ConfigureAwait(false);
      }).ConfigureAwait(false);
      return await upload.CompleteCoreAsync(null, null, cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      await AbandonAsync(upload).ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>Writes a blob from a stream, read to its end, or a staged blob for a null name.</summary>
  internal async Task<(BlobProperties Properties, long ExpiresTicks)> WriteAsync(string name, Stream content, BlobUploadOptions options,
      CancellationToken cancellationToken)
  {
    using var piece = new RentedBuffer(PieceBytes);
    var length = await BlobStreams.FillAsync(content, piece.Array.AsMemory(0, PieceBytes), cancellationToken).ConfigureAwait(false);
    if (length < PieceBytes)
      return await PutAsync(name, piece.Array.AsMemory(0, length), options, cancellationToken).ConfigureAwait(false);
    // The first part's buffer, which the upload hands to the part that sends it; the last of them to end with it returns it.
    using var first = new RentedBuffer(PartBytes);
    piece.Array.AsSpan(0, length).CopyTo(first.Array);
    piece.Dispose();
    var upload = await BeginUploadAsync(name, options, ephemeral: true, cancellationToken).ConfigureAwait(false);
    try
    {
      await UploadPartsAsync(upload, content, first, length, cancellationToken).ConfigureAwait(false);
      return await upload.CompleteCoreAsync(null, null, cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      await AbandonAsync(upload).ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>
  /// Uploads a stream's bytes as parts: the first ones filled in memory and several at once, the rest each read as it
  /// goes, so a stream as large as a blob may be needs neither its whole length known nor more parts than an upload has.
  /// Each part owns its buffer, which it returns once it went out.
  /// </summary>
  static async Task UploadPartsAsync(RemoteBlobUpload upload, Stream content, RentedBuffer first, int firstLength, CancellationToken cancellationToken)
  {
    var running = new List<Task>();
    var number = 0;
    var buffer = first;
    var filled = firstLength;
    var ended = false;
    try
    {
      while (!ended && number < BufferedParts)
      {
        filled += await BlobStreams.FillAsync(content, buffer.Array.AsMemory(filled, PartBytes - filled), cancellationToken).ConfigureAwait(false);
        ended = filled < PartBytes;
        if (filled == 0)
          break;
        var part = buffer;
        var partLength = filled;
        var partNumber = ++number;
        buffer = null;
        // The part's task owns its buffer from here on, and returns it once the part went out.
#pragma warning disable CA2025
        running.Add(Task.Run(() => UploadBufferedPartAsync(upload, partNumber, part, partLength, cancellationToken), CancellationToken.None));
#pragma warning restore CA2025
        if (running.Count == PartsAtOnce)
        {
          var done = await Task.WhenAny(running).ConfigureAwait(false);
          running.Remove(done);
          await done.ConfigureAwait(false);
        }
        if (!ended)
        {
          buffer = new RentedBuffer(PartBytes);
          filled = 0;
        }
      }
      buffer?.Dispose();
      buffer = null;
      await Task.WhenAll(running).ConfigureAwait(false);
      // A stream longer than the parts in memory goes on in large parts, each read from the stream as it goes out.
      var probe = new byte[1];
      while (!ended)
      {
        if (await content.ReadAsync(probe, cancellationToken).ConfigureAwait(false) == 0)
          break;
        using var bounded = new BoundedStream(content, StreamedPartBytes);
        bounded.Prepend(probe[0]);
        await upload.UploadPartAsync(++number, bounded, cancellationToken).ConfigureAwait(false);
        ended = bounded.SourceEnded;
      }
    }
    catch
    {
      buffer?.Dispose();
      try
      {
        await Task.WhenAll(running).ConfigureAwait(false);
      }
      catch (Exception)
      {
        // The first failure is the one the upload reports.
      }
      throw;
    }
  }

  /// <summary>Uploads a part from a buffer it owns, and returns the buffer once the part went out.</summary>
  static async Task UploadBufferedPartAsync(RemoteBlobUpload upload, int number, RentedBuffer part, int length, CancellationToken cancellationToken)
  {
    using (part)
      await upload.UploadPartAsync(number, part.Array.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Aborts an upload the client made of a large blob that failed; its connection aborts it too if it closes.</summary>
  static async Task AbandonAsync(RemoteBlobUpload upload)
  {
    try
    {
      await upload.AbortAsync(CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
    }
  }

  /// <summary>Writes a blob in one request, or a staged blob for a null name.</summary>
  async Task<(BlobProperties Properties, long ExpiresTicks)> PutAsync(string name, ReadOnlyMemory<byte> content, BlobUploadOptions options,
      CancellationToken cancellationToken)
  {
    var checksum = WireBlobs.ChecksumText(XxHash3.HashToUInt64(content.Span));
    if (name == null)
    {
      var stage = await container.CallAsync(WireBlobCalls.Stage, (options, checksum, content), cancellationToken).ConfigureAwait(false);
      return (stage.Properties, stage.ExpiresAt.UtcTicks);
    }
    return (await container.CallAsync(WireBlobCalls.Put, (name, options, checksum, content), cancellationToken).ConfigureAwait(false), 0);
  }

  /// <summary>Appends bytes to a blob: in one request when they fit, else in pieces.</summary>
  internal async Task<BlobProperties> AppendAsync(string name, ReadOnlyMemory<byte> content, BlobAppendOptions options, CancellationToken cancellationToken)
  {
    if (content.Length <= PieceBytes)
      return await AppendOnceAsync(name, content, options, cancellationToken).ConfigureAwait(false);
    return await AppendInPiecesAsync(name, options, append => append.SendAsync(content, cancellationToken), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Appends a stream's bytes, read to its end, to a blob: in one request when they fit, else in pieces.</summary>
  internal async Task<BlobProperties> AppendAsync(string name, Stream content, BlobAppendOptions options, CancellationToken cancellationToken)
  {
    using var current = new RentedBuffer(PieceBytes);
    using var next = new RentedBuffer(PieceBytes);
    var length = await BlobStreams.FillPieceAsync(content, current.Array, cancellationToken).ConfigureAwait(false);
    if (length < PieceBytes)
      return await AppendOnceAsync(name, current.Array.AsMemory(0, length), options, cancellationToken).ConfigureAwait(false);
    return await AppendInPiecesAsync(name, options,
        append => append.SendAsync(content, current.Array, length, next.Array, BlobLimits.MaximumPartSize, cancellationToken), cancellationToken)
        .ConfigureAwait(false);
  }

  async Task<BlobProperties> AppendOnceAsync(string name, ReadOnlyMemory<byte> content, BlobAppendOptions options, CancellationToken cancellationToken)
  {
    var checksum = WireBlobs.ChecksumText(XxHash3.HashToUInt64(content.Span));
    return await container.CallAsync(WireBlobCalls.Append, (name, UploadOptionsOf(options), options?.ExpectedSize ?? -1, checksum, content),
        cancellationToken).ConfigureAwait(false);
  }

  Task<BlobProperties> AppendInPiecesAsync(string name, BlobAppendOptions options, Func<BlobPieceSession, Task> send, CancellationToken cancellationToken)
      => BlobPieceSession.WriteAsync(container.Records, WireBlobCalls.BeginAppend, container.Target,
          (name, UploadOptionsOf(options), options?.ExpectedSize ?? -1), WireBlobCalls.CommitAppend, send, cancellationToken);

  /// <summary>The options an append writes its blob with: its content type, metadata and conditions.</summary>
  static BlobUploadOptions UploadOptionsOf(BlobAppendOptions options)
      => options == null ? null : new BlobUploadOptions { ContentType = options.ContentType, Metadata = options.Metadata, Conditions = options.Conditions };
}
