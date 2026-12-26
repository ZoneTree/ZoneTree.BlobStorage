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

  internal static readonly WireCall<BackupRequest, BlobBackup> Execute = new(WireBlobs.Service, "blob.backup",
      new WireFields<BackupRequest>(static (writer, request) =>
      {
        writer.WriteByte((byte)request.Action);
        writer.WriteString(request.Name);
        writer.WriteBool(request.Option);
      }, static (ref FormatReader reader) => new((BackupAction)reader.ReadByte(), reader.ReadString(), reader.ReadBool())), Backup);
}
