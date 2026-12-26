namespace ZoneTree.BlobStorage.Protocol;

/// <summary>A blob of a batch upload's request.</summary>
internal readonly record struct WireUploadEntry(string Name, BlobUploadOptions Options, string Checksum, ReadOnlyMemory<byte> Content)
{
  internal void Write(FormatWriter writer)
  {
    writer.WriteString(Name);
    WireBlobs.WriteUploadOptions(writer, Options);
    writer.WriteString(Checksum);
    writer.WriteBytes(Content.Span);
  }

  /// <summary>Reads the entries of a request, whose contents stay in its bytes.</summary>
  /// <exception cref="InvalidDataException">The bytes are malformed, more than a batch has, or hold too many entries or too large a blob.</exception>
  internal static WireUploadEntry[] ReadAll(int count, ReadOnlyMemory<byte> bytes)
  {
    if (count is < 0 or > WireBlobs.MaximumBatchNames || bytes.Length > WireBlobs.BatchBytes)
      throw FormatReader.Malformed();
    var reader = new FormatReader(bytes);
    var entries = new WireUploadEntry[count];
    for (var i = 0; i < count; ++i)
    {
      entries[i] = new(reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadString(), reader.ReadBytes());
      if (entries[i].Content.Length > WireBlobs.MaximumBatchedBytes)
        throw FormatReader.Malformed();
    }
    reader.EnsureEnd();
    return entries;
  }
}

/// <summary>
/// What a batch upload's reply says of a blob: its properties, without the names the client has, or the error that is its own.
/// </summary>
internal readonly record struct WireUploadOutcome(BlobProperties Properties, string ErrorCode, string ErrorMessage)
{
  /// <summary>The outcome of a blob that was not stored, for an error that refuses it.</summary>
  internal static WireUploadOutcome Refused(Exception error) => new(null, WireErrors.CodeOf(error), error.Message);

  /// <summary>The error of an outcome that has one, which refuses the blob.</summary>
  /// <remarks>Throws an error that refuses nothing, after which the blob may have been stored.</remarks>
  internal Exception ReadRefusal()
  {
    var error = WireErrors.From(ErrorCode, ErrorMessage);
    return WireErrors.IsRefusal(error) ? error : throw error;
  }

  internal static readonly WireFields<WireUploadOutcome[]> Fields = new(static (writer, outcomes) =>
  {
    writer.WriteVarUInt((ulong)outcomes.Length);
    foreach (var outcome in outcomes)
    {
      writer.WriteString(outcome.ErrorCode);
      if (outcome.ErrorCode == null)
        WireBlobs.WriteProperties(writer, outcome.Properties);
      else
        writer.WriteString(outcome.ErrorMessage);
    }
  }, static (ref FormatReader reader) =>
  {
    var outcomes = new WireUploadOutcome[reader.ReadCount(WireBlobs.MaximumBatchNames)];
    for (var i = 0; i < outcomes.Length; ++i)
      outcomes[i] = reader.ReadString() is { } code
          ? new(null, code, reader.ReadString()) : new(WireBlobs.ReadProperties(ref reader), null, null);
    return outcomes;
  });
}
