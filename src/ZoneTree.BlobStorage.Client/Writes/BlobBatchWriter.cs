using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// Uploads many blobs a batch at a time. A batch is a copy of its blobs' bytes, sent once it holds
/// <see cref="TargetBytes"/>, so the bytes that wait are bounded. A few batches are under way at once, within what
/// <see cref="ZoneTreeBlobClient.BatchesAhead"/> leaves. A large blob goes alone, in place of a batch. One that takes an
/// upload in parts sends several at once and holds one of the uploads its connection may have, so these go one by one.
/// </summary>
internal sealed class BlobBatchWriter(RemoteBlobContainer container, RemoteBlobWriter writer)
{
  const int Depth = 4;
  const int TargetBytes = 1024 * 1024;

  internal async Task<IReadOnlyList<BlobProperties>> WriteAsync(IEnumerable<BlobUploadContent> blobs, CancellationToken cancellationToken)
  {
    using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var budget = container.Storage.BatchesAhead;
    var running = new Queue<(Task<BlobUploadResult[]> Results, bool Ahead, bool InParts)>(Depth);
    var results = new List<BlobUploadResult>();
    var names = new List<string>();
    var body = WireOutput.Take();

    async Task CompleteFirstAsync()
    {
      var (first, ahead, _) = running.Peek();
      await ((Task)first).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      running.Dequeue();
      if (ahead)
        budget.Release();
      results.AddRange(await first.ConfigureAwait(false));
    }

    // Waits for a place among the requests under way. The only one under way needs none of the client's budget.
    async Task<bool> EnterAsync()
    {
      while (running.Count == Depth || running.Count != 0 && !budget.Wait(0, CancellationToken.None))
        await CompleteFirstAsync().ConfigureAwait(false);
      return running.Count != 0;
    }

    async Task SendAsync()
    {
      if (names.Count == 0)
        return;
      var ahead = await EnterAsync().ConfigureAwait(false);
      var (batch, sent) = (names.ToArray(), body);
      names.Clear();
      body = WireOutput.Take();
      running.Enqueue((SendBatchAsync(batch, sent, ending.Token), ahead, false));
    }

    try
    {
      foreach (var blob in blobs)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (Refusal(blob) is { } refusal)
        {
          // The blob keeps its place among the results.
          await SendAsync().ConfigureAwait(false);
          var ahead = await EnterAsync().ConfigureAwait(false);
          running.Enqueue((Task.FromResult<BlobUploadResult[]>([new(blob.Name, null, refusal)]), ahead, false));
          continue;
        }
        if (blob.Content.Length > WireBlobs.MaximumBatchedBytes)
        {
          await SendAsync().ConfigureAwait(false);
          var inParts = blob.Content.Length > WireBlobs.MaximumPieceBytes;
          while (inParts && running.Any(request => request.InParts))
            await CompleteFirstAsync().ConfigureAwait(false);
          var ahead = await EnterAsync().ConfigureAwait(false);
          running.Enqueue((SendAloneAsync(blob, ending.Token), ahead, inParts));
          continue;
        }
        names.Add(blob.Name);
        new WireUploadEntry(blob.Name, blob.Options, WireBlobs.ChecksumText(XxHash3.HashToUInt64(blob.Content.Span)), blob.Content)
            .Write(new FormatWriter(body));
        if (body.Written.Length >= TargetBytes || names.Count == WireBlobs.MaximumBatchNames)
          await SendAsync().ConfigureAwait(false);
      }
      await SendAsync().ConfigureAwait(false);
      while (running.Count != 0)
        await CompleteFirstAsync().ConfigureAwait(false);
    }
    finally
    {
      body.Dispose();
      if (running.Count != 0)
        await ending.CancelAsync().ConfigureAwait(false);
      foreach (var (rest, ahead, _) in running)
      {
        await ((Task)rest).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (ahead)
          budget.Release();
      }
    }
    if (results.Exists(result => result.Error != null))
      throw new BlobUploadManyException(results);
    return results.ConvertAll(result => result.Properties);
  }

  static ArgumentException Refusal(BlobUploadContent blob)
  {
    try
    {
      BlobNames.ValidateBlob(blob.Name);
      BlobNames.ValidateUpload(blob.Options);
      return null;
    }
    catch (ArgumentException error) { return error; }
  }

  async Task<BlobUploadResult[]> SendBatchAsync(string[] names, WireOutput body, CancellationToken cancellationToken)
  {
    using (body)
    {
      var outcomes = await container.CallAsync(WireBlobCalls.PutMany, (names.Length, body.Written), cancellationToken).ConfigureAwait(false);
      if (outcomes.Length != names.Length)
        throw FormatReader.Malformed();
      var results = new BlobUploadResult[names.Length];
      for (var i = 0; i < names.Length; ++i)
        results[i] = outcomes[i] is { ErrorCode: { } code } failed
            ? new(names[i], null, WireErrors.From(code, failed.ErrorMessage))
            : new(names[i], outcomes[i].Properties with { Container = container.Name, Name = names[i] }, null);
      return results;
    }
  }

  async Task<BlobUploadResult[]> SendAloneAsync(BlobUploadContent blob, CancellationToken cancellationToken)
  {
    try
    {
      return [new(blob.Name, (await writer.WriteAsync(blob.Name, blob.Content, blob.Options, cancellationToken).ConfigureAwait(false)).Properties, null)];
    }
    catch (Exception error) when (WireErrors.IsRefusal(error))
    {
      return [new(blob.Name, null, error)];
    }
  }
}
