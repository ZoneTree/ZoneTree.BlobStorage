namespace ZoneTree.BlobStorage.Protocol;

internal static class WirePermissions
{
  internal static void Write(FormatWriter writer, ObjectPermissions permissions)
  {
    writer.WriteByte((byte)permissions.Everyone);
    writer.WriteMap(permissions.Principals, static (writer, held) => writer.WriteByte((byte)held));
  }

  /// <exception cref="ArgumentException">A principal has no identity or comes twice, or a permission is not defined.</exception>
  internal static ObjectPermissions Read(ref FormatReader reader)
  {
    var everyone = (BlobPermissions)reader.ReadByte();
    var principals = new Dictionary<string, BlobPermissions>(StringComparer.Ordinal);
    for (var count = reader.ReadCount(); count > 0; --count)
    {
      if (!principals.TryAdd(reader.ReadString() ?? string.Empty, (BlobPermissions)reader.ReadByte()))
        throw new ArgumentException("The permissions name a principal twice.");
    }
    var permissions = new ObjectPermissions { Everyone = everyone, Principals = principals };
    permissions.Validate();
    return permissions;
  }

  internal static ObjectPermissions Read(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var permissions = Read(ref reader);
    reader.EnsureEnd();
    return permissions;
  }

  internal static void WriteOptional(FormatWriter writer, ObjectPermissions permissions)
  {
    writer.WriteBool(permissions != null);
    if (permissions != null)
      Write(writer, permissions);
  }

  internal static ObjectPermissions ReadOptional(ref FormatReader reader) => reader.ReadBool() ? Read(ref reader) : null;
}
