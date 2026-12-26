using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>How a batch upload changes its blobs, as an encrypted container does.</summary>
/// <param name="MostBytes">The size of the largest blob that still fits a batch once it is changed.</param>
/// <param name="Convert">Gives what goes to the server for a small blob, which may use the same memory each time, and turns the properties back.</param>
/// <param name="Upload">Uploads a blob that is too large for a batch.</param>
internal sealed record BlobBatchConversion(
    int MostBytes,
    Func<BlobUploadContent, (BlobUploadContent Stored, Func<BlobProperties, BlobProperties> Reveal)> Convert,
    Func<BlobUploadContent, CancellationToken, Task<BlobProperties>> Upload);

/// <summary>
/// Uploads many blobs a batch at a time. A batch is a copy of its blobs' bytes, sent once it holds
/// <see cref="TargetBytes"/>, so the bytes that wait are bounded. A few batches are under way at once. A large
/// blob goes alone, in place of a batch. One that takes an upload in parts sends several at once and holds one of the
/// uploads its connection may have, so these go one by one.
/// </summary>
internal sealed class BlobBatchWriter(RemoteBlobContainer container, BlobBatchConversion conversion)
{
  const int TargetBytes = 1024 * 1024;
  readonly int mostBytes = conversion?.MostBytes ?? WireBlobs.MaximumBatchedBytes;

  internal async Task<IReadOnlyList<BlobProperties>> WriteAsync(IEnumerable<BlobUploadContent> blobs, CancellationToken cancellationToken)
  {
    await using var requests = new BlobBatchRequests<BlobUploadResult>(container.Storage, cancellationToken);
    var names = new List<(string Name, Func<BlobProperties, BlobProperties> Reveal)>();
    var body = WireOutput.Take();

    async Task SendAsync()
    {
      if (names.Count == 0)
        return;
      await requests.AddAsync(token =>
      {
        var (batch, sent) = (names.ToArray(), body);
        names.Clear();
        body = WireOutput.Take();
        return SendBatchAsync(batch, sent, token);
      }).ConfigureAwait(false);
    }

    List<BlobUploadResult> results;
    try
    {
      foreach (var blob in blobs)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var (stored, reveal) = (blob, (Func<BlobProperties, BlobProperties>)null);
        if (Refusal(blob, ref stored, ref reveal) is { } refusal)
        {
          // The blob keeps its place among the results.
          await SendAsync().ConfigureAwait(false);
          await requests.AddAsync([new(blob.Name, null, refusal)]).ConfigureAwait(false);
          continue;
        }
        if (blob.Content.Length > mostBytes)
        {
          await SendAsync().ConfigureAwait(false);
          await AddAloneAsync(requests, blob).ConfigureAwait(false);
          continue;
        }
        names.Add((blob.Name, reveal));
        new WireUploadEntry(stored.Name, stored.Options, WireBlobs.ChecksumText(XxHash3.HashToUInt64(stored.Content.Span)), stored.Content)
            .Write(new FormatWriter(body));
        if (body.Written.Length >= TargetBytes || names.Count == WireBlobs.MaximumBatchNames)
          await SendAsync().ConfigureAwait(false);
      }
      await SendAsync().ConfigureAwait(false);
      results = await requests.CompleteAsync().ConfigureAwait(false);
    }
    finally { body.Dispose(); }
    if (results.Exists(result => result.Error != null))
      throw new BlobUploadManyException(results);
    return results.ConvertAll(result => result.Properties);
  }

  // The loop above captures no blob, which would allocate for each one, the small ones too.
  Task AddAloneAsync(BlobBatchRequests<BlobUploadResult> requests, BlobUploadContent blob)
      => requests.AddAsync(token => SendAloneAsync(blob, token), exclusive: blob.Content.Length > WireBlobs.MaximumPieceBytes);

  ArgumentException Refusal(BlobUploadContent blob, ref BlobUploadContent stored, ref Func<BlobProperties, BlobProperties> reveal)
  {
    try
    {
      BlobNames.ValidateBlob(blob.Name);
      BlobNames.ValidateUpload(blob.Options);
      if (conversion != null && blob.Content.Length <= mostBytes)
        (stored, reveal) = conversion.Convert(blob);
      return null;
    }
    catch (ArgumentException error) { return error; }
  }

  async Task<BlobUploadResult[]> SendBatchAsync((string Name, Func<BlobProperties, BlobProperties> Reveal)[] names, WireOutput body, CancellationToken cancellationToken)
  {
    using (body)
    {
      var outcomes = await container.CallAsync(WireBlobCalls.PutMany, (names.Length, body.Written), cancellationToken).ConfigureAwait(false);
      if (outcomes.Length != names.Length)
        throw FormatReader.Malformed();
      var results = new BlobUploadResult[names.Length];
      for (var i = 0; i < names.Length; ++i)
      {
        var (name, reveal) = names[i];
        if (outcomes[i].ErrorCode != null)
        {
          results[i] = new(name, null, outcomes[i].ReadRefusal());
          continue;
        }
        var properties = outcomes[i].Properties with { Container = container.Name, Name = name };
        results[i] = new(name, reveal == null ? properties : reveal(properties), null);
      }
      return results;
    }
  }

  async Task<BlobUploadResult[]> SendAloneAsync(BlobUploadContent blob, CancellationToken cancellationToken)
  {
    try
    {
      var upload = conversion == null ? container.UploadAsync(blob.Name, blob.Content, blob.Options, cancellationToken)
          : conversion.Upload(blob, cancellationToken);
      return [new(blob.Name, await upload.ConfigureAwait(false), null)];
    }
    catch (Exception error) when (WireErrors.IsRefusal(error))
    {
      return [new(blob.Name, null, error)];
    }
  }
}
