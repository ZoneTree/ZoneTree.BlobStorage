using System.Runtime.CompilerServices;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed record BlobSegment(BlobExtentLocation Extent, int Index, long From, int Count, int Part,
    bool StartsPart, bool EndsPart);

/// <summary>
/// The segments of a download's range, in order: of a blob's extents, or of each part's, whose extents the download
/// reads as it reaches the part.
/// </summary>
internal static class BlobSegments
{
  internal static async IAsyncEnumerable<BlobSegment> OfAsync(BlobLayout layout,
      Func<int, CancellationToken, Task<(BlobExtentLocation[] Extents, IReadOnlyList<long> Volumes)>> partLayout,
      [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    var end = layout.Offset + layout.Length;
    if (layout.Extents != null)
    {
      var start = 0L;
      for (var index = 0; index < layout.Extents.Count && start < end; ++index)
      {
        var extent = layout.Extents[index];
        if (Cut(layout, extent, index, start, layout.Volumes, part: 0, startsPart: false, endsPart: false) is { } segment)
          yield return segment;
        start += extent.PayloadLength;
      }
      yield break;
    }
    var partStart = 0L;
    foreach (var part in layout.Parts)
    {
      if (partStart >= end)
        yield break;
      var partEnd = partStart + part.Size;
      if (partEnd > layout.Offset)
      {
        // A part the range holds from its first byte to its last is checked against its checksum.
        var whole = partStart >= layout.Offset && partEnd <= end;
        var (extents, volumes) = await partLayout(part.Number, cancellationToken).ConfigureAwait(false);
        var start = partStart;
        for (var index = 0; index < extents.Length; ++index)
        {
          var segment = Cut(layout, extents[index], WireBlobLayouts.PartIndex(part.Number, index), start, volumes, part.Number,
              startsPart: whole && index == 0, endsPart: whole && index == extents.Length - 1);
          if (segment != null)
            yield return segment;
          start += extents[index].PayloadLength;
        }
      }
      partStart = partEnd;
    }
  }

  /// <summary>The run of an extent's bytes that falls in the range, or null for none.</summary>
  static BlobSegment Cut(BlobLayout layout, BlobExtentLocation extent, int index, long start, IReadOnlyList<long> volumes,
      int part, bool startsPart, bool endsPart)
  {
    var end = layout.Offset + layout.Length;
    var from = Math.Max(layout.Offset, start);
    var to = Math.Min(end, start + extent.PayloadLength);
    if (from >= to)
      return null;
    return new BlobSegment(extent, index, from - start, (int)(to - from), part, startsPart, endsPart);
  }
}
