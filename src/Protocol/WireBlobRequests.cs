namespace ZoneTree.BlobStorage.Protocol;

/// <summary>A read of an extent's bytes: <c>blob.extent.read</c>.</summary>
internal readonly struct BlobExtentReadRequest(long container, byte[] key, Guid writeId, int index, BlobExtentLocation extent, long offset, long count)
    : IWireMessage
{
  public void Write(FormatWriter writer)
  {
    writer.WriteLong(container);
    writer.WriteBytes(key);
    writer.WriteGuid(writeId);
    writer.WriteVarUInt((uint)index);
    WireBlobLayouts.WriteExtent(writer, extent);
    writer.WriteLong(offset);
    writer.WriteLong(count);
  }

  internal static (byte[] Key, Guid WriteId, int Index, BlobExtentLocation Extent, long Offset, long Count) ReadFields(ref FormatReader reader)
      => (reader.ReadBytes().ToArray(), reader.ReadGuid(), unchecked((int)reader.ReadUInt()), WireBlobLayouts.ReadExtent(ref reader), reader.ReadLong(), reader.ReadLong());
}
