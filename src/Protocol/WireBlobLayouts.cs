namespace ZoneTree.BlobStorage.Protocol;

/// <summary>Where an extent of a blob's bytes is: its volume, where its header starts, and its lengths.</summary>
internal readonly record struct BlobExtentLocation(long Volume, long Offset, int HeaderLength, long PayloadLength)
{
  /// <summary>Every extent starts at a multiple of this many bytes.</summary>
  internal const int Alignment = 8;

  /// <summary>The bytes the extent takes in its volume, up to where the next one may start.</summary>
  internal long StoredLength => (HeaderLength + PayloadLength + Alignment - 1) & ~(long)(Alignment - 1);

  /// <summary>Where the extent's bytes of the blob start in its volume.</summary>
  internal long PayloadOffset => Offset + HeaderLength;
}

/// <summary>A part of a blob made of parts, as its record and a download's layout hold it.</summary>
internal readonly record struct BlobPartSummary(int Number, long Size, ulong Checksum);

internal static class WireBlobLayouts
{
  /// <summary>
  /// A part's extents carry their part's number above this many bits of the extent's place in the part, as an unsigned
  /// 32-bit index, so a part's number goes up to 65535.
  /// </summary>
  internal const int PartShift = 16;

  /// <summary>The index an extent of a part carries: its part's number and its place in the part.</summary>
  internal static int PartIndex(int part, int extent) => unchecked((int)(((uint)part << PartShift) | (uint)extent));

  /// <summary>Whether an extent's index is of a part's extent, rather than of a blob in one request.</summary>
  internal static bool IsPartIndex(int index) => (uint)index >> PartShift != 0;

  /// <summary>The part's number and the extent's place in it, of a part's extent.</summary>
  internal static (int Part, int Extent) SplitPartIndex(int index)
      => ((int)((uint)index >> PartShift), (int)((uint)index & ((1u << PartShift) - 1)));
}
