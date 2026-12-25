namespace ZoneTree.BlobStorage.Protocol;

internal static class WireMaintenance
{
  internal static readonly WireCall<ValueTuple, BlobMaintenanceStatus> Status = new(WireBlobs.ControlService, "maintenance.status",
      Fields.None, new(static (writer, status) =>
      {
        writer.WriteBool(status.IsMerging);
        writer.WriteLong(status.InMemoryRecordCount);
        writer.WriteVarUInt((ulong)status.ReadOnlySegmentCount);
        writer.WriteLong(status.DiskSegmentRecordCount);
        writer.WriteLongs(status.BottomSegmentRecordCounts);
      }, static (ref FormatReader reader) => new(reader.ReadBool(), reader.ReadLong(), reader.ReadInt(), reader.ReadLong(), reader.ReadLongs())));

  internal static readonly WireCall<MaintenanceRequest, ValueTuple> Execute = new(WireBlobs.Service, "maintenance.execute",
      new(static (writer, request) =>
      {
        writer.WriteByte((byte)request.Action);
        writer.WriteVarUInt((ulong)request.From);
        writer.WriteVarUInt((ulong)request.To);
      }, static (ref FormatReader reader) => new((MaintenanceAction)reader.ReadByte(), reader.ReadInt(), reader.ReadInt())), Fields.None);
}
