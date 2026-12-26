using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

internal abstract class BlobPieceWriter : IDisposable
{
  readonly XxHash3 Checksum = new();
  readonly List<BlobExtentLocation> Extents = [];
  readonly BlobVolumeHolds Holds = new();
  readonly byte[] ExtentKey;
  readonly Guid ExtentWrite;
  readonly int ExtentPart;
  long length;
  const int Idle = 0, Busy = 1, Ended = 2;
  int state;

  /// <param name="key">The key of the blob the part is of, which its extents name.</param>
  /// <param name="writeId">The write the part is under.</param>
  /// <param name="number">The part's number.</param>
  /// <param name="what">How messages name the write.</param>
  protected BlobPieceWriter(byte[] key, Guid writeId, int number, string what)
  {
    ExtentKey = key;
    ExtentWrite = writeId;
    ExtentPart = number;
    What = what;
  }

  /// <summary>How messages name the write.</summary>
  protected string What { get; }

  /// <summary>The writer of the volume the part's extents go to.</summary>
  protected abstract BlobVolumeWriter Writer { get; }

  /// <summary>The id of the container the write is to.</summary>
  internal long Container => Writer.Container;

  /// <summary>Appends the next piece of the bytes.</summary>
  /// <exception cref="InvalidOperationException">The piece does not start where the bytes so far end, the write ended, or it runs another request.</exception>
  /// <exception cref="ArgumentException">The piece is larger than a request carries, or the part would be larger than a part may be.</exception>
  internal async Task AppendAsync(long offset, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
  {
    if (bytes.Length > WireBlobs.MaximumPieceBytes)
      throw new ArgumentException($"A piece of {What} has at most {WireBlobs.MaximumPieceBytes} bytes.", nameof(bytes));
    Enter();
    try
    {
      if (offset != length)
        throw new InvalidOperationException($"{What} continues at byte {length}, not {offset}.");
      if (length + bytes.Length > BlobLimits.MaximumPartSize)
        throw new ArgumentException($"{What} has at most {BlobLimits.MaximumPartSize} bytes.", nameof(bytes));
      if (bytes.IsEmpty)
        return;
      var writer = Writer;
      for (var index = 0; index < BlobExtentFormat.Extents(bytes.Length); ++index)
      {
        var payload = BlobExtentFormat.PayloadOf(bytes, index);
        var header = BlobExtentFormat.CreateHeader(ExtentKey, ExtentWrite, BlobExtentFormat.PartIndex(ExtentPart, Extents.Count), payload.Span);
        BlobExtentLocation location;
        try
        {
          location = await writer.AppendAsync(header, payload, Holds, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
          // An extent that may be written in part leaves the write without a way on.
          Dispose();
          throw;
        }
        Checksum.Append(payload.Span);
        Extents.Add(location);
        length += payload.Length;
      }
    }
    finally
    {
      Exit();
    }
  }

  /// <summary>
  /// Ends the write: its bytes, once their length and checksum are the ones the client gave, are recorded as the part,
  /// while the volumes stay open for the record, and the write ends with the record either way.
  /// </summary>
  /// <exception cref="BlobCorruptionException">The bytes have another length or checksum than the client's.</exception>
  protected async Task<T> CommitAsync<T>(long expectedLength, string expectedChecksum, Func<BlobPartRecord, Task<T>> record)
  {
    Enter();
    try
    {
      if (expectedLength != length)
        throw new BlobCorruptionException($"{What} received {length} bytes, not {expectedLength}.");
      var checksum = Checksum.GetCurrentHashAsUInt64();
      WireBlobs.ExpectChecksum(BlobKeys.TextOf(ExtentKey), expectedChecksum, checksum);
      return await record(new BlobPartRecord(length, checksum, [.. Extents])).ConfigureAwait(false);
    }
    finally
    {
      Dispose();
      Exit();
    }
  }

  /// <exception cref="InvalidOperationException">The write ended, or runs another request.</exception>
  void Enter()
  {
    var previous = Interlocked.CompareExchange(ref state, Busy, Idle);
    if (previous == Ended)
      throw new InvalidOperationException($"{What} ended.");
    if (previous == Busy)
      throw new InvalidOperationException($"{What} takes one request at a time.");
  }

  // A disconnect may end a busy writer. Only the active operation can then
  // release its volumes and pass the append turn to the next writer.
  void Exit()
  {
    if (Interlocked.CompareExchange(ref state, Idle, Busy) == Ended)
      Release();
  }

  public void Dispose()
  {
    if (Interlocked.Exchange(ref state, Ended) == Idle)
      Release();
    GC.SuppressFinalize(this);
  }

  void Release()
  {
    try { Holds.Dispose(); }
    finally { OnEnded(); }
  }

  /// <summary>What the write lets go as it ends, once.</summary>
  protected virtual void OnEnded()
  {
  }
}

internal sealed class BlobPartWriter : BlobPieceWriter
{
  readonly BlobDatabase Blobs;
  readonly long ContainerId;
  readonly Guid Upload;
  readonly byte[] Target;
  readonly int PartNumber;

  /// <param name="blobs">Local database.</param>
  /// <param name="container">Container identifier.</param>
  /// <param name="upload">Multipart upload identifier.</param>
  /// <param name="number">Part number.</param>
  /// <param name="target">The key of the blob the upload creates, as the upload gave it.</param>
  /// <exception cref="ArgumentOutOfRangeException">The part's number is out of range.</exception>
  /// <exception cref="ArgumentException">The key is not a blob's.</exception>
  /// <exception cref="BlobUploadNotFoundException">The upload's id is not one.</exception>
  internal BlobPartWriter(BlobDatabase blobs, long container, string upload, byte[] target, int number)
      : base(Validate(target), Parse(upload), Validate(number), $"Part {number} of the {BlobKeys.Describe(target)}")
  {
    Blobs = blobs;
    ContainerId = container;
    Upload = Parse(upload);
    Target = target;
    PartNumber = number;
    blobs.Store(container).Core.ThrowUnlessWritable();
  }

  static byte[] Validate(byte[] target)
      => BlobKeys.IsBlobKey(target) ? target : throw new ArgumentException("A part names the key of the blob its upload creates, as the upload gave it.", nameof(target));

  static int Validate(int number)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(number, 1, nameof(number));
    ArgumentOutOfRangeException.ThrowIfGreaterThan(number, BlobLimits.MaximumParts, nameof(number));
    return number;
  }

  static Guid Parse(string upload)
      => BlobKeys.TryParseUpload(upload, out var writeId) ? writeId : throw new BlobUploadNotFoundException($"'{upload}' is not the id of an upload.");

  protected override BlobVolumeWriter Writer => Blobs.Store(ContainerId).Core.Writer;

  /// <summary>Writes a part in one request, and returns it once it is recorded.</summary>
  internal async Task<BlobPart> PutAsync(string checksum, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
  {
    if (bytes.Length > WireBlobs.MaximumPieceBytes)
      throw new ArgumentException($"A part in one request has at most {WireBlobs.MaximumPieceBytes} bytes.", nameof(bytes));
    try
    {
      await AppendAsync(0, bytes, cancellationToken).ConfigureAwait(false);
      return await CommitAsync(bytes.Length, checksum, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      Dispose();
    }
  }

  internal Task<BlobPart> CommitAsync(long expectedLength, string expectedChecksum, CancellationToken cancellationToken)
      => CommitAsync(expectedLength, expectedChecksum, async part =>
      {
        await Blobs.Store(ContainerId).Uploads.RecordPartAsync(Upload, Target, PartNumber, part, cancellationToken).ConfigureAwait(false);
        return part.Part(PartNumber);
      });
}

internal sealed class BlobAppendWriter : BlobPieceWriter
{
  readonly BlobAppends Appends;
  readonly BlobVolumeWriter VolumeWriter;
  readonly IDisposable Turn;

  internal BlobAppendWriter(BlobAppends appends, BlobVolumeWriter writer, string name, Guid writeId, int number, BlobRecord existing,
      BlobUploadOptions creation, IDisposable turn)
      : base(BlobKeys.OfBlob(name), writeId, number, $"The append to blob '{name}'")
  {
    Appends = appends;
    VolumeWriter = writer;
    Name = name;
    WriteId = writeId;
    Number = number;
    Existing = existing;
    Creation = creation;
    Turn = turn;
  }

  protected override BlobVolumeWriter Writer => VolumeWriter;

  internal string Name { get; }

  internal byte[] Key => BlobKeys.OfBlob(Name);

  /// <summary>The append blob's write, which its appends' parts are under.</summary>
  internal Guid WriteId { get; }

  /// <summary>The number of the part the append becomes.</summary>
  internal int Number { get; }

  /// <summary>The blob's version the append began on; null when the append creates the blob.</summary>
  internal BlobRecord Existing { get; }

  /// <summary>The content type and metadata of a blob the append creates.</summary>
  internal BlobUploadOptions Creation { get; }

  /// <summary>
  /// Commits the next append and returns the updated blob properties.
  /// </summary>
  /// <exception cref="BlobCorruptionException">The bytes have another length or checksum than the client's.</exception>
  /// <exception cref="BlobConditionFailedException">The blob changed since the append began.</exception>
  internal Task<BlobProperties> CommitAsync(long expectedLength, string expectedChecksum, CancellationToken cancellationToken)
      => CommitAsync(expectedLength, expectedChecksum, part => Appends.CommitAsync(this, part, cancellationToken));

  /// <summary>The blob's turn passes to its next append.</summary>
  protected override void OnEnded() => Turn.Dispose();
}
