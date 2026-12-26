namespace ZoneTree.BlobStorage.Protocol;

/// <summary>What a batch delete's reply says of a blob: whether it was deleted, or the error that is its own.</summary>
internal readonly record struct WireDeleteOutcome(bool Deleted, string ErrorCode, string ErrorMessage)
{
  /// <summary>The outcome of a delete that did nothing, for an error that refuses it.</summary>
  internal static WireDeleteOutcome Refused(Exception error) => new(false, WireErrors.CodeOf(error), error.Message);

  internal static readonly WireFields<WireDeleteOutcome[]> Fields = new(static (writer, outcomes) =>
  {
    writer.WriteVarUInt((ulong)outcomes.Length);
    foreach (var outcome in outcomes)
    {
      writer.WriteString(outcome.ErrorCode);
      if (outcome.ErrorCode == null)
        writer.WriteBool(outcome.Deleted);
      else
        writer.WriteString(outcome.ErrorMessage);
    }
  }, static (ref FormatReader reader) =>
  {
    var outcomes = new WireDeleteOutcome[reader.ReadCount(WireBlobs.MaximumBatchNames)];
    for (var i = 0; i < outcomes.Length; ++i)
      outcomes[i] = reader.ReadString() is { } code ? new(false, code, reader.ReadString()) : new(reader.ReadBool(), null, null);
    return outcomes;
  });

  /// <summary>The blobs of a batch delete's request.</summary>
  internal static readonly WireFields<BlobDeletion[]> Requests = new(static (writer, blobs) =>
  {
    writer.WriteVarUInt((ulong)blobs.Length);
    foreach (var (name, conditions) in blobs)
    {
      writer.WriteString(name);
      WireBlobs.WriteConditions(writer, conditions);
    }
  }, static (ref FormatReader reader) =>
  {
    var blobs = new BlobDeletion[reader.ReadCount(WireBlobs.MaximumBatchNames)];
    for (var i = 0; i < blobs.Length; ++i)
      blobs[i] = new(reader.ReadString(), WireBlobs.ReadConditions(ref reader));
    return blobs;
  });
}
