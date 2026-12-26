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
  /// <exception cref="InvalidDataException">The bytes are malformed, or hold more entries than a batch has.</exception>
  internal static WireUploadEntry[] ReadAll(int count, ReadOnlyMemory<byte> bytes)
  {
    if (count is < 0 or > WireBlobs.MaximumBatchNames)
      throw FormatReader.Malformed();
    var reader = new FormatReader(bytes);
    var entries = new WireUploadEntry[count];
    for (var i = 0; i < count; ++i)
      entries[i] = new(reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadString(), reader.ReadBytes());
    reader.EnsureEnd();
    return entries;
  }
}

/// <summary>
/// What a batch upload's reply says of a blob: its properties, without the names the client has, or the error that is its own.
/// </summary>
internal readonly record struct WireUploadOutcome(BlobProperties Properties, string ErrorCode, string ErrorMessage)
{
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
    var outcomes = new WireUploadOutcome[reader.ReadCount()];
    for (var i = 0; i < outcomes.Length; ++i)
      outcomes[i] = reader.ReadString() is { } code
          ? new(null, code, reader.ReadString()) : new(WireBlobs.ReadProperties(ref reader), null, null);
    return outcomes;
  });
}
