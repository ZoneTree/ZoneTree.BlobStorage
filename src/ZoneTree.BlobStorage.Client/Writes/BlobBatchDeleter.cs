using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>Deletes many blobs a batch at a time, with a few batches under way at once.</summary>
internal sealed class BlobBatchDeleter(RemoteBlobContainer container)
{
  /// <summary>The names of a batch. With the longest names and conditions they are far below what a message may hold.</summary>
  const int BatchNames = 1024;

  internal async Task<IReadOnlyList<bool>> DeleteAsync(IEnumerable<BlobDeletion> blobs, CancellationToken cancellationToken)
  {
    await using var requests = new BlobBatchRequests<BlobDeletionResult>(container.Storage, cancellationToken);
    var batch = new List<BlobDeletion>();

    async Task SendAsync()
    {
      if (batch.Count == 0)
        return;
      var sent = batch.ToArray();
      batch.Clear();
      await requests.AddAsync(token => SendBatchAsync(sent, token)).ConfigureAwait(false);
    }

    foreach (var blob in blobs)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (Refusal(blob) is { } refusal)
      {
        // The blob keeps its place among the results.
        await SendAsync().ConfigureAwait(false);
        await requests.AddAsync([new(blob.Name, false, refusal)]).ConfigureAwait(false);
        continue;
      }
      batch.Add(blob);
      if (batch.Count == BatchNames)
        await SendAsync().ConfigureAwait(false);
    }
    await SendAsync().ConfigureAwait(false);
    var results = await requests.CompleteAsync().ConfigureAwait(false);
    if (results.Exists(result => result.Error != null))
      throw new BlobDeleteManyException(results);
    return results.ConvertAll(result => result.Deleted);
  }

  static ArgumentException Refusal(BlobDeletion blob)
  {
    try
    {
      BlobNames.ValidateBlob(blob.Name);
      BlobNames.ValidateConditions(blob.Conditions, nameof(blob));
      return null;
    }
    catch (ArgumentException error) { return error; }
  }

  async Task<BlobDeletionResult[]> SendBatchAsync(BlobDeletion[] blobs, CancellationToken cancellationToken)
  {
    var outcomes = await container.CallAsync(WireBlobCalls.DeleteMany, blobs, cancellationToken).ConfigureAwait(false);
    if (outcomes.Length != blobs.Length)
      throw FormatReader.Malformed();
    var results = new BlobDeletionResult[blobs.Length];
    for (var i = 0; i < blobs.Length; ++i)
    {
      var (deleted, code, message) = outcomes[i];
      results[i] = new(blobs[i].Name, deleted, code == null ? null : WireErrors.ReadRefusal(code, message));
    }
    return results;
  }
}
