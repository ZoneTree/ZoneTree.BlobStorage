namespace ZoneTree.BlobStorage.Protocol;

/// <summary>The calls that create and manage backups.</summary>
internal static class WireBackups
{
  static void Write(FormatWriter writer, BlobBackup backup)
  {
    writer.WriteString(backup.Name);
    writer.WriteLong(backup.CreatedAt.UtcTicks);
    writer.WriteVarUInt((ulong)backup.Containers);
    writer.WriteLong(backup.Blobs);
    writer.WriteLong(backup.Size);
    writer.WriteLong(backup.SentBytes);
    writer.WriteBool(backup.IsDamaged);
  }

  static BlobBackup Read(ref FormatReader reader) => new(reader.ReadString(), new(reader.ReadLong(), TimeSpan.Zero), reader.ReadInt(),
      reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadBool());

  /// <summary>A backup, as the replies and the backups themselves store it.</summary>
  internal static readonly WireFields<BlobBackup> Backup = new(Write, Read);

  internal static readonly WireCall<ValueTuple, IReadOnlyList<BlobBackup>> List = new(WireBlobs.Service, "blob.backup.list", Fields.None,
      new WireFields<IReadOnlyList<BlobBackup>>(static (writer, backups) =>
      {
        writer.WriteVarUInt((ulong)backups.Count);
        foreach (var backup in backups)
          Write(writer, backup);
      }, static (ref FormatReader reader) =>
      {
        var backups = new BlobBackup[reader.ReadCount()];
        for (var i = 0; i < backups.Length; ++i)
          backups[i] = Read(ref reader);
        return backups;
      }));

  internal const string ReadRecords = "blob.backup.records";
  internal const string ReadPiece = "blob.backup.piece";

  // The steps of the stream of records: a chunk that the reader has, one with its content, and the end of a container.
  internal const byte StoredChunk = 1;
  internal const byte SentChunk = 2;
  internal const byte ContainerEnd = 3;
  internal const int HashLength = 32;

  internal static readonly WireCall<ValueTuple, Guid> Store = new(WireBlobs.Service, "blob.backup.store", Fields.None, Fields.Guid);

  internal static readonly WireCall<KnownRecords, SnapshotInfo> Begin = new(WireBlobs.Service, "blob.backup.begin",
      new WireFields<KnownRecords>(static (writer, known) =>
      {
        writer.WriteGuid(known.Run);
        writer.WriteVarUInt((ulong)known.Changes.Count);
        foreach (var (id, changes) in known.Changes)
        {
          writer.WriteLong(id);
          writer.WriteLong(changes);
        }
      }, static (ref FormatReader reader) =>
      {
        var run = reader.ReadGuid();
        var changes = new Dictionary<long, long>();
        for (var remaining = reader.ReadCount(); remaining > 0; --remaining)
          changes[reader.ReadLong()] = reader.ReadLong();
        return new(run, changes);
      }),
      new WireFields<SnapshotInfo>(static (writer, info) =>
      {
        writer.WriteGuid(info.Id);
        writer.WriteGuid(info.Run);
        writer.WriteVarUInt((ulong)info.Containers);
        writer.WriteBytes(info.Catalog);
        writer.WriteVarUInt((ulong)info.Contents.Length);
        foreach (var container in info.Contents)
        {
          writer.WriteLong(container.Id);
          writer.WriteLong(container.Changes);
          writer.WriteLong(container.Blobs);
          writer.WriteBool(container.IsKnown);
        }
      }, static (ref FormatReader reader) =>
      {
        var (id, run, count, catalog) = (reader.ReadGuid(), reader.ReadGuid(), reader.ReadInt(), reader.ReadBytes().ToArray());
        var contents = new SnapshotContainer[reader.ReadCount()];
        for (var i = 0; i < contents.Length; ++i)
          contents[i] = new(Positive(reader.ReadLong()), reader.ReadLong(), reader.ReadLong(), reader.ReadBool());
        return new(id, run, count, catalog, contents);
      }));

  internal static readonly WireCall<Guid, IReadOnlyList<SnapshotVolume>> Volumes = new(WireBlobs.Service, "blob.backup.volumes", Fields.Guid,
      new WireFields<IReadOnlyList<SnapshotVolume>>(static (writer, volumes) =>
      {
        writer.WriteVarUInt((ulong)volumes.Count);
        foreach (var volume in volumes)
          Write(writer, volume);
      }, static (ref FormatReader reader) =>
      {
        var volumes = new SnapshotVolume[reader.ReadCount()];
        for (var i = 0; i < volumes.Length; ++i)
          volumes[i] = ReadVolume(ref reader);
        return volumes;
      }));

  internal static readonly WireCall<(Guid Snapshot, bool Completed), ValueTuple> End = new(WireBlobs.Service, "blob.backup.end",
      new WireFields<(Guid Snapshot, bool Completed)>(static (writer, end) =>
      {
        writer.WriteGuid(end.Snapshot);
        writer.WriteBool(end.Completed);
      }, static (ref FormatReader reader) => (reader.ReadGuid(), reader.ReadBool())), Fields.None);

  static long Positive(long value) => value > 0 ? value : throw FormatReader.Malformed();

  internal static void Write(FormatWriter writer, SnapshotVolume volume)
  {
    writer.WriteLong(volume.Container);
    writer.WriteLong(volume.Number);
    writer.WriteLong((long)volume.Identity);
    writer.WriteLong(volume.Length);
  }

  internal static SnapshotVolume ReadVolume(ref FormatReader reader)
      => new(Positive(reader.ReadLong()), Positive(reader.ReadLong()), (ulong)reader.ReadLong(), Positive(reader.ReadLong()));

  internal static readonly WireCall<BackupRequest, BlobBackup> Execute = new(WireBlobs.Service, "blob.backup",
      new WireFields<BackupRequest>(static (writer, request) =>
      {
        writer.WriteByte((byte)request.Action);
        writer.WriteString(request.Name);
        writer.WriteBool(request.Option);
      }, static (ref FormatReader reader) => new((BackupAction)reader.ReadByte(), reader.ReadString(), reader.ReadBool())), Backup);
}
