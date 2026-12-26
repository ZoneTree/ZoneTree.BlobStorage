using System.Buffers;
using System.Buffers.Binary;

namespace ZoneTree.BlobStorage.Server;

/// <summary>A volume of a backup, up to a length, in pieces that follow each other. The last one may reach past the length.</summary>
internal sealed record BackupVolume(long Number, ulong Identity, long Length, VolumePiece[] Pieces);

/// <summary>A container of a backup: the hashes of its record chunks one after the other, and its volumes.</summary>
internal sealed record BackupContainer(long Id, long Blobs, long RecordBytes, byte[] Chunks, BackupVolume[] Volumes)
{
  internal IEnumerable<ReadOnlyMemory<byte>> ChunkHashes()
  {
    for (var offset = 0; offset < Chunks.Length; offset += RecordChunks.HashLength)
      yield return Chunks.AsMemory(offset, RecordChunks.HashLength);
  }

  internal IEnumerable<(string Name, VolumePiece Piece)> PiecesOf(BackupVolume volume)
  {
    var name = BackupNames.Volume(Id, volume.Number, volume.Identity);
    return volume.Pieces.Select(piece => (BackupNames.Piece(name, piece), piece));
  }
}

/// <summary>
/// What a backup consists of. It is written last, so a backup that has one is complete, and it names every object the
/// backup needs, so no backup depends on another.
/// </summary>
/// <remarks>Two checked records follow each other: the summary that lists show, and the rest.</remarks>
internal sealed record BackupManifest(BlobBackup Summary, Guid StoreId, byte[] Catalog, BackupContainer[] Containers)
{
  const byte Format = 1;
  const int MaximumSummary = 4096;

  internal byte[] Encode()
  {
    var output = new ArrayBufferWriter<byte>();
    CheckedRecords.Write(output, Summary, static (writer, summary) =>
    {
      writer.WriteByte(Format);
      WireBackups.Backup.Write(writer, summary);
    });
    CheckedRecords.Write(output, this, static (writer, manifest) =>
    {
      writer.WriteGuid(manifest.StoreId);
      writer.WriteBytes(manifest.Catalog);
      writer.WriteVarUInt((ulong)manifest.Containers.Length);
      foreach (var container in manifest.Containers)
      {
        writer.WriteLong(container.Id);
        writer.WriteLong(container.Blobs);
        writer.WriteLong(container.RecordBytes);
        writer.WriteBytes(container.Chunks);
        writer.WriteVarUInt((ulong)container.Volumes.Length);
        foreach (var volume in container.Volumes)
        {
          writer.WriteLong(volume.Number);
          writer.WriteLong((long)volume.Identity);
          writer.WriteLong(volume.Length);
          // Each piece starts where the one before it ends.
          writer.WriteLongs(volume.Pieces.Select(static piece => piece.End).ToArray());
        }
      }
    });
    return output.WrittenSpan.ToArray();
  }

  /// <exception cref="InvalidDataException">The manifest is damaged, or that of another backup.</exception>
  internal static BackupManifest Decode(string name, byte[] bytes)
  {
    var position = 0;
    if (!CheckedRecords.TryRead(bytes, ref position, out var summary) || !CheckedRecords.TryRead(bytes, ref position, out var payload) ||
        position != bytes.Length)
      throw new InvalidDataException($"The description of backup '{name}' is damaged.");
    var described = DecodeSummary(name, summary);
    var reader = new FormatReader(payload);
    var store = reader.ReadGuid();
    var catalog = reader.ReadBytes().ToArray();
    var containers = new BackupContainer[reader.ReadCount()];
    for (var i = 0; i < containers.Length; ++i)
    {
      var (id, blobs, recordBytes) = (reader.ReadLong(), reader.ReadLong(), reader.ReadLong());
      var chunks = reader.ReadBytes().ToArray();
      var volumes = new BackupVolume[reader.ReadCount()];
      for (var j = 0; j < volumes.Length; ++j)
      {
        var (number, identity, length) = (reader.ReadLong(), (ulong)reader.ReadLong(), reader.ReadLong());
        var ends = reader.ReadLongs();
        var pieces = new VolumePiece[ends.Length];
        for (var (k, start) = (0, 0L); k < pieces.Length; start = ends[k++])
          pieces[k] = ends[k] > start ? new(start, ends[k]) : throw FormatReader.Malformed();
        if (number <= 0 || pieces.Length == 0 || pieces[^1].Start >= length || pieces[^1].End < length)
          throw FormatReader.Malformed();
        volumes[j] = new(number, identity, length, pieces);
      }
      if (id <= 0 || chunks.Length % RecordChunks.HashLength != 0)
        throw FormatReader.Malformed();
      containers[i] = new(id, blobs, recordBytes, chunks, volumes);
    }
    reader.EnsureEnd();
    return new(described, store, catalog, containers);
  }

  static BlobBackup DecodeSummary(string name, ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    if (reader.ReadByte() != Format)
      throw new InvalidDataException($"Backup '{name}' has a format this version does not know.");
    var summary = WireBackups.Backup.Read(ref reader);
    reader.EnsureEnd();
    return summary.Name == name ? summary : throw new InvalidDataException($"The description of backup '{name}' is that of '{summary.Name}'.");
  }

  /// <summary>Reads the summary from the start of a manifest, without the rest.</summary>
  /// <exception cref="InvalidDataException">The summary is damaged, or that of another backup.</exception>
  internal static async Task<BlobBackup> ReadSummaryAsync(string name, Stream manifest, CancellationToken token)
  {
    var header = new byte[CheckedRecords.HeaderLength];
    var read = await manifest.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
    var length = BinaryPrimitives.ReadInt32LittleEndian(header);
    if (read == header.Length && length is > 0 and <= MaximumSummary)
    {
      var record = new byte[header.Length + length];
      header.CopyTo(record, 0);
      var body = record.AsMemory(header.Length);
      var position = 0;
      if (await manifest.ReadAtLeastAsync(body, length, throwOnEndOfStream: false, token).ConfigureAwait(false) == length &&
          CheckedRecords.TryRead(record, ref position, out var payload))
        return DecodeSummary(name, payload);
    }
    throw new InvalidDataException($"The description of backup '{name}' is damaged.");
  }

  /// <summary>The names of the objects the backup needs, which can repeat.</summary>
  internal IEnumerable<string> Objects()
  {
    foreach (var container in Containers)
    {
      foreach (var hash in container.ChunkHashes())
        yield return BackupNames.Chunk(hash.Span);
      foreach (var volume in container.Volumes)
        foreach (var (name, _) in container.PiecesOf(volume))
          yield return name;
    }
  }
}
