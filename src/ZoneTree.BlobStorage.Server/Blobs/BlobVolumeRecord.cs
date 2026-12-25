namespace ZoneTree.BlobStorage.Server;

/// <summary>The states of a volume as its container's records hold it.</summary>
internal enum BlobVolumeState : byte
{
  /// <summary>Its writer appends to it.</summary>
  Open = 0,

  /// <summary>Nothing appends to it: its bytes are fixed, and compaction may copy what blobs use out of it.</summary>
  Sealed = 1,

  /// <summary>No blob uses it; its file goes once no download reads it.</summary>
  Retired = 2
}

internal sealed record BlobVolumeRecord(
    long Number, BlobVolumeState State, long Size, long End, long RetiredTicks)
{
  const byte Format = 1;

  /// <summary>The bytes a copy of the volume takes: its end once sealed, or its size.</summary>
  internal long StoredSize => End > 0 ? End : Size;

  internal byte[] Encode() => FormatBytes.Of(this, static (writer, volume) =>
  {
    writer.WriteByte(Format);
    writer.WriteByte((byte)volume.State);
    writer.WriteLong(volume.Size);
    writer.WriteLong(volume.End);
    writer.WriteLong(volume.RetiredTicks);
  });

  /// <exception cref="BlobCorruptionException">The record cannot be read.</exception>
  internal static BlobVolumeRecord Decode(long number, byte[] value)
  {
    try
    {
      var reader = new FormatReader(value);
      if (reader.ReadByte() != Format)
        throw new InvalidDataException();
      var state = reader.ReadByte();
      if (state > (byte)BlobVolumeState.Retired)
        throw new InvalidDataException();
      var record = new BlobVolumeRecord(number, (BlobVolumeState)state, reader.ReadLong(), reader.ReadLong(), reader.ReadLong());
      reader.EnsureEnd();
      return record;
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
    {
      throw new BlobCorruptionException($"The record of volume {number} is malformed.");
    }
  }
}
