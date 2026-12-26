namespace ZoneTree.BlobStorage.Protocol;

internal enum UserAction : byte { Create, Password, Permissions, Disable, Enable, Disconnect, Delete, CreateCertificate }

internal sealed class UserChange(UserAction action, string name, BlobUserPermissions grants = null, string verifier = null)
{
  internal UserAction Action => action;
  internal string Name => name;
  internal BlobUserPermissions Grants => grants;
  internal string Verifier => verifier;

  internal static UserChange WithPassword(UserAction action, string name, string password, BlobUserPermissions grants = null)
  {
    ArgumentException.ThrowIfNullOrEmpty(password);
    var credential = Scram.Derive(password, Scram.NewSalt(), Scram.DefaultIterations);
    return new(action, name, grants, Scram.FormatVerifier(credential));
  }
}

internal static class WireUsers
{
  internal static readonly WireCall<ValueTuple, IReadOnlyList<BlobUserInfo>> List = new(WireBlobs.Service, "user.list",
      Fields.None, new(static (writer, users) =>
      {
        writer.WriteVarUInt((ulong)users.Count);
        foreach (var user in users)
        {
          writer.WriteString(user.Name);
          writer.WriteBool(user.IsAdmin);
          writer.WriteBool(user.CanCreate);
          writer.WriteBool(user.IsDisabled);
          writer.WriteBool(user.IsCertificateOnly);
          writer.WriteBool(user.CanBackUp);
        }
      }, static (ref FormatReader reader) =>
      {
        List<BlobUserInfo> users = [];
        for (var remaining = reader.ReadCount(); remaining > 0; --remaining)
          users.Add(new(reader.ReadString(), reader.ReadBool(), reader.ReadBool(), reader.ReadBool()) { IsCertificateOnly = reader.ReadBool(), CanBackUp = reader.ReadBool() });
        return users;
      }));

  // The reply tells a caller whose own session was revoked to close after receiving the acknowledgement.
  internal static readonly WireCall<UserChange, bool> Change = new(WireBlobs.Service, "user.change",
      new(static (writer, change) =>
      {
        writer.WriteByte((byte)change.Action);
        writer.WriteString(change.Name);
        if (change.Action is UserAction.Create or UserAction.CreateCertificate or UserAction.Permissions)
        {
          writer.WriteBool(change.Grants.IsAdmin);
          writer.WriteBool(change.Grants.CanCreate);
          writer.WriteBool(change.Grants.CanBackUp);
        }
        if (change.Action is UserAction.Create or UserAction.Password)
          writer.WriteString(change.Verifier);
      }, static (ref FormatReader reader) =>
      {
        var action = (UserAction)reader.ReadByte();
        var name = reader.ReadString();
        var grants = action is UserAction.Create or UserAction.CreateCertificate or UserAction.Permissions
            ? new BlobUserPermissions { IsAdmin = reader.ReadBool(), CanCreate = reader.ReadBool(), CanBackUp = reader.ReadBool() } : null;
        var verifier = action is UserAction.Create or UserAction.Password ? reader.ReadString() : null;
        return new(action, name, grants, verifier);
      }), Fields.Flag);
}
