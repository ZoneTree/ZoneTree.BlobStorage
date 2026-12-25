using System.IO.Hashing;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// The checks of a download's bytes as its reader gets them: a download of a whole blob against the blob's checksum as
/// it ends, and each part a download reads whole against the part's checksum, whose parts' checksums make the blob's.
/// </summary>
internal sealed class BlobDownloadChecks
{
  readonly string Name;
  readonly BlobLayout Layout;
  readonly XxHash3 Whole;
  XxHash3 part;

  /// <exception cref="BlobCorruptionException">The checksums of the blob's parts do not make the blob's.</exception>
  internal BlobDownloadChecks(string name, BlobLayout layout)
  {
    Name = name;
    Layout = layout;
    if (layout.Parts != null)
    {
      if (layout.PartsChecksumText != layout.Properties.Checksum)
        throw new BlobCorruptionException($"The parts of blob '{name}' do not have its checksum {layout.Properties.Checksum}.");
    }
    else if (layout.Offset == 0 && layout.Length == layout.Properties.Size)
      Whole = new XxHash3();
  }

  /// <summary>Records that the reader gets a segment's bytes from here on: a part it reads whole is checked from its first byte.</summary>
  internal void Started(BlobSegment segment)
  {
    if (segment.StartsPart)
      part = new XxHash3();
  }

  /// <summary>Records bytes the reader got.</summary>
  internal void Read(ReadOnlySpan<byte> bytes)
  {
    Whole?.Append(bytes);
    part?.Append(bytes);
  }

  /// <summary>Records that the reader got a segment's last byte: a part read whole is checked against its checksum.</summary>
  /// <exception cref="BlobCorruptionException">The part's bytes do not have its checksum.</exception>
  internal void Ended(BlobSegment segment)
  {
    if (!segment.EndsPart || part == null)
      return;
    var summary = Layout.Parts.First(candidate => candidate.Number == segment.Part);
    WireBlobs.ExpectChecksum(Name, WireBlobs.ChecksumText(summary.Checksum), part.GetCurrentHashAsUInt64());
    part = null;
  }

  /// <summary>Records that the reader got the range's last byte: a whole blob is checked against its checksum.</summary>
  /// <exception cref="BlobCorruptionException">The blob's bytes do not have its checksum.</exception>
  internal void Completed()
  {
    if (Whole != null)
      WireBlobs.ExpectChecksum(Name, Layout.Properties.Checksum, Whole.GetCurrentHashAsUInt64());
  }
}
