namespace ZoneTree.BlobStorage.Protocol;

internal static class WireBlobCalls
{
  const string Service = WireBlobs.Service;
  internal static readonly WireCall<long, int> Drain = new(WireBlobs.ControlService, "blob.drain", Fields.Id,
      new(static (writer, count) => writer.WriteVarUInt((ulong)count), static (ref FormatReader reader) => reader.ReadInt()));
  internal static readonly WireCall<ValueTuple, ValueTuple> SyncWal = new(Service, "blob.sync-wal", Fields.None, Fields.None);

  static readonly WireFields<BlobProperties> Properties = new(WireBlobs.WriteProperties, WireBlobs.ReadProperties);

  static readonly WireFields<(long Id, string Name)> Container = new(WireBlobs.WriteContainer, WireBlobs.ReadContainer);

  static readonly WireFields<BlobPart> Part = new(WireBlobs.WritePart, WireBlobs.ReadPart);

  static readonly WireFields<BlobLayout> Layout = new(WireBlobLayouts.WriteLayout,
      static (ref FormatReader reader) => WireBlobLayouts.ReadLayout(reader.ReadRest()));

  static readonly WireFields<BlobUploadInfo> Upload = new(WireBlobs.WriteUpload, static (ref FormatReader reader) => WireBlobs.ReadUpload(reader.ReadRest()));

  /// <summary>The id of an upload in parts.</summary>
  static readonly WireFields<string> UploadId = Fields.Name;

  // Containers: their creation by name, which names no container yet, and their administration.

  internal static readonly WireFields<(string Name, bool ExcludedFromBackups, bool Versioning,
      BlobContainerQuota Quota, BlobContainerRetention Retention, ObjectPermissions Permissions)> Creation = new(static (writer, creation) =>
      {
        writer.WriteString(creation.Name);
        writer.WriteBool(creation.ExcludedFromBackups);
        writer.WriteBool(creation.Versioning);
        WireBlobs.WriteQuota(writer, creation.Quota);
        WireBlobs.WriteRetention(writer, creation.Retention);
        WirePermissions.WriteOptional(writer, creation.Permissions);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadBool(), reader.ReadBool(),
          WireBlobs.ReadQuota(ref reader), WireBlobs.ReadRetention(ref reader), WirePermissions.ReadOptional(ref reader)));

  internal static readonly WireCall<(string Name, bool ExcludedFromBackups, bool Versioning,
      BlobContainerQuota Quota, BlobContainerRetention Retention, ObjectPermissions Permissions), (long Id, string Name)> CreateContainer = new(Service,
      WireBlobs.CreateContainer, Creation, Container, isLong: true);

  /// <summary>Finds a container, or creates it as <see cref="CreateContainer"/> does.</summary>
  internal static readonly WireCall<(string Name, bool ExcludedFromBackups, bool Versioning,
      BlobContainerQuota Quota, BlobContainerRetention Retention, ObjectPermissions Permissions), (long Id, string Name)> GetOrCreateContainer = new(Service,
      WireBlobs.GetOrCreateContainer, Creation, Container, isLong: true);

  /// <summary>Targets a container by its name.</summary>
  internal static readonly WireCall<ValueTuple, (long Id, string Name)> GetContainer = new(Service, WireBlobs.GetContainer,
      Fields.None, Container);

  /// <summary>Targets a container by its name.</summary>
  internal static readonly WireCall<ValueTuple, bool> DeleteContainer = new(Service, WireBlobs.DeleteContainer, Fields.None, Fields.Flag);

  internal static readonly WireCall<ValueTuple, IReadOnlyList<string>> ListContainers = new(Service, WireBlobs.ListContainers, Fields.None,
      new WireFields<IReadOnlyList<string>>(static (writer, names) => writer.WriteStrings(names), static (ref FormatReader reader) => reader.ReadStrings()));

  /// <summary>Targets a container by its name.</summary>
  internal static readonly WireCall<ValueTuple, BlobContainerProperties> ContainerProperties = new(Service, WireBlobs.ContainerProperties, Fields.None,
      new WireFields<BlobContainerProperties>(WireBlobs.WriteContainerProperties, WireBlobs.ReadContainerProperties));

  internal static readonly WireCall<ValueTuple, BlobServerStatistics> ServerStatistics = new(Service, WireBlobs.ServerStatistics,
      Fields.None, new WireFields<BlobServerStatistics>(WireBlobs.WriteServerStatistics, WireBlobs.ReadServerStatistics));

  // The calls below but the writes in pieces target a container by its id.

  internal static readonly WireCall<bool, ValueTuple> SetVersioning = new(Service, WireBlobs.SetVersioning, Fields.Flag, Fields.None);

  internal static readonly WireCall<BlobContainerQuota, ValueTuple> SetQuota = new(Service, WireBlobs.SetQuota,
      new WireFields<BlobContainerQuota>(WireBlobs.WriteQuota, WireBlobs.ReadQuota), Fields.None);

  internal static readonly WireCall<BlobContainerRetention, ValueTuple> SetRetention = new(Service, WireBlobs.SetRetention,
      new WireFields<BlobContainerRetention>(WireBlobs.WriteRetention, WireBlobs.ReadRetention), Fields.None);

  internal static readonly WireCall<ValueTuple, ObjectPermissions> GetPermissions = new(Service, WireBlobs.GetPermissions, Fields.None,
      new WireFields<ObjectPermissions>(WirePermissions.Write, WirePermissions.Read));

  internal static readonly WireCall<ObjectPermissions, ValueTuple> SetPermissions = new(Service, WireBlobs.SetPermissions,
      new WireFields<ObjectPermissions>(WirePermissions.Write, WirePermissions.Read), Fields.None);

  internal static readonly WireCall<ValueTuple, BlobContainerStatistics> ContainerStatistics = new(Service, WireBlobs.ContainerStatistics, Fields.None,
      new WireFields<BlobContainerStatistics>(WireBlobs.WriteContainerStatistics, WireBlobs.ReadContainerStatistics));

  // Blobs.

  internal static readonly WireCall<(string Name, BlobUploadOptions Options, string Checksum, ReadOnlyMemory<byte> Content), BlobProperties> Put = new(
      Service, WireBlobs.Put,
      new WireFields<(string Name, BlobUploadOptions Options, string Checksum, ReadOnlyMemory<byte> Content)>(static (writer, put) =>
      {
        writer.WriteString(put.Name);
        WireBlobs.WriteUploadOptions(writer, put.Options);
        writer.WriteString(put.Checksum);
        writer.WriteBytes(put.Content.Span);
      }, static (ref FormatReader reader) => (reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadString(), reader.ReadBytes())),
      Properties,
      content: static x => x.Content, withContent: static (x, bytes) => x with { Content = bytes });

  /// <summary>Stores many blobs, each on its own: the reply has an outcome for each, in their order.</summary>
  internal static readonly WireCall<(int Count, ReadOnlyMemory<byte> Entries), WireUploadOutcome[]> PutMany = new(Service, WireBlobs.PutMany,
      new WireFields<(int Count, ReadOnlyMemory<byte> Entries)>(static (writer, put) =>
      {
        writer.WriteVarUInt((ulong)put.Count);
        writer.WriteBytes(put.Entries.Span);
      }, static (ref FormatReader reader) => (reader.ReadInt(), reader.ReadBytes())), WireUploadOutcome.Fields,
      content: static x => x.Entries, withContent: static (x, bytes) => x with { Entries = bytes });

  /// <exception cref="ArgumentNullException">The request names no blob.</exception>
  internal static readonly WireCall<string, BlobProperties> Head = new(Service, WireBlobs.Head,
      new WireFields<string>(static (writer, name) => writer.WriteString(name),
          static (ref FormatReader reader) => reader.ReadString() ?? throw new ArgumentNullException("name")), Properties);

  internal static readonly WireCall<(string Name, BlobConditions Conditions), bool> Delete = new(Service, WireBlobs.Delete,
      new WireFields<(string Name, BlobConditions Conditions)>(static (writer, delete) =>
      {
        writer.WriteString(delete.Name);
        WireBlobs.WriteConditions(writer, delete.Conditions);
      }, static (ref FormatReader reader) => (reader.ReadString(), WireBlobs.ReadConditions(ref reader))), Fields.Flag);

  /// <summary>Deletes many blobs, each on its own: the reply has an outcome for each, in their order.</summary>
  internal static readonly WireCall<BlobDeletion[], WireDeleteOutcome[]> DeleteMany = new(Service, WireBlobs.DeleteMany,
      WireDeleteOutcome.Requests, WireDeleteOutcome.Fields);

  internal static readonly WireCall<(string Prefix, string Delimiter, int PageSize, string Token), BlobListing> List = new(Service, WireBlobs.List,
      new WireFields<(string Prefix, string Delimiter, int PageSize, string Token)>(static (writer, list) =>
      {
        writer.WriteString(list.Prefix);
        writer.WriteString(list.Delimiter);
        writer.WriteVarUInt((ulong)list.PageSize);
        writer.WriteString(list.Token);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), reader.ReadInt(), reader.ReadString())),
      new WireFields<BlobListing>(WireBlobs.WriteListing, WireBlobs.ReadListing));

  internal static readonly WireCall<(string SourceContainer, string SourceName, string SourceVersionTag, BlobConditions SourceConditions, string Name,
      BlobConditions Conditions, string ContentType, IReadOnlyDictionary<string, string> Metadata), BlobProperties> Copy = new(Service, WireBlobs.Copy,
      new WireFields<(string SourceContainer, string SourceName, string SourceVersionTag, BlobConditions SourceConditions, string Name,
          BlobConditions Conditions, string ContentType, IReadOnlyDictionary<string, string> Metadata)>(static (writer, copy) =>
      {
        writer.WriteString(copy.SourceContainer);
        writer.WriteString(copy.SourceName);
        writer.WriteString(copy.SourceVersionTag);
        WireBlobs.WriteConditions(writer, copy.SourceConditions);
        writer.WriteString(copy.Name);
        WireBlobs.WriteConditions(writer, copy.Conditions);
        writer.WriteString(copy.ContentType);
        writer.WriteBool(copy.Metadata != null);
        if (copy.Metadata != null)
          writer.WriteStringMap(copy.Metadata);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), reader.ReadString(), WireBlobs.ReadConditions(ref reader),
          reader.ReadString(), WireBlobs.ReadConditions(ref reader), reader.ReadString(), reader.ReadBool() ? reader.ReadStringMap() : null)),
      Properties, isLong: true);

  /// <summary>Renames a blob, and replaces its metadata unless they are null.</summary>
  internal static readonly WireCall<(string Name, string NewName, BlobConditions Conditions, BlobConditions DestinationConditions,
      IReadOnlyDictionary<string, string> Metadata), BlobProperties>
      Rename = new(Service, WireBlobs.Rename,
          new WireFields<(string Name, string NewName, BlobConditions Conditions, BlobConditions DestinationConditions,
              IReadOnlyDictionary<string, string> Metadata)>(static (writer, rename) =>
          {
            writer.WriteString(rename.Name);
            writer.WriteString(rename.NewName);
            WireBlobs.WriteConditions(writer, rename.Conditions);
            WireBlobs.WriteConditions(writer, rename.DestinationConditions);
            WriteReplacement(writer, rename.Metadata);
          }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), WireBlobs.ReadConditions(ref reader),
              WireBlobs.ReadConditions(ref reader), ReadReplacement(ref reader))), Properties);

  /// <summary>Replaces the metadata of a version of a blob, whose bytes and tag stay; false if the blob has no such version.</summary>
  internal static readonly WireCall<(string Name, string VersionTag, IReadOnlyDictionary<string, string> Metadata), bool> SetMetadata = new(Service,
      WireBlobs.SetMetadata,
      new WireFields<(string Name, string VersionTag, IReadOnlyDictionary<string, string> Metadata)>(static (writer, set) =>
      {
        writer.WriteString(set.Name);
        writer.WriteString(set.VersionTag);
        writer.WriteStringMap(set.Metadata);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), reader.ReadStringMap())), Fields.Flag);

  /// <summary>Writes metadata that replace those there are, or null to leave them.</summary>
  static void WriteReplacement(FormatWriter writer, IReadOnlyDictionary<string, string> metadata)
  {
    writer.WriteBool(metadata != null);
    if (metadata != null)
      writer.WriteStringMap(metadata);
  }

  static IReadOnlyDictionary<string, string> ReadReplacement(ref FormatReader reader) => reader.ReadBool() ? reader.ReadStringMap() : null;

  internal static readonly WireCall<(string Name, BlobUploadOptions Options, long ExpectedSize, string Checksum, ReadOnlyMemory<byte> Content),
      BlobProperties> Append = new(Service, WireBlobs.Append,
          new WireFields<(string Name, BlobUploadOptions Options, long ExpectedSize, string Checksum, ReadOnlyMemory<byte> Content)>(
              static (writer, append) =>
              {
                writer.WriteString(append.Name);
                WireBlobs.WriteUploadOptions(writer, append.Options);
                writer.WriteLong(append.ExpectedSize);
                writer.WriteString(append.Checksum);
                writer.WriteBytes(append.Content.Span);
              }, static (ref FormatReader reader) => (reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadLong(), reader.ReadString(),
                  reader.ReadBytes())), Properties,
      content: static x => x.Content, withContent: static (x, bytes) => x with { Content = bytes });

  /// <summary>Begins an append in pieces, and replies with the id of the write the connection holds.</summary>
  internal static readonly WireCall<(string Name, BlobUploadOptions Options, long ExpectedSize), long> BeginAppend = new(Service, WireBlobs.BeginAppend,
      new WireFields<(string Name, BlobUploadOptions Options, long ExpectedSize)>(static (writer, append) =>
      {
        writer.WriteString(append.Name);
        WireBlobs.WriteUploadOptions(writer, append.Options);
        writer.WriteLong(append.ExpectedSize);
      }, static (ref FormatReader reader) => (reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadLong())), Fields.Id);

  // Downloads.

  internal static readonly WireCall<(string Name, string VersionTag, long Offset, long Length, BlobConditions Conditions, Guid Lease), BlobLayout>
      Download = new(Service, WireBlobs.Download,
          new WireFields<(string Name, string VersionTag, long Offset, long Length, BlobConditions Conditions, Guid Lease)>(static (writer, download) =>
          {
            writer.WriteString(download.Name);
            writer.WriteString(download.VersionTag);
            writer.WriteLong(download.Offset);
            writer.WriteLong(download.Length);
            WireBlobs.WriteConditions(writer, download.Conditions);
            writer.WriteGuid(download.Lease);
          }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), reader.ReadLong(), reader.ReadLong(),
              WireBlobs.ReadConditions(ref reader), reader.ReadGuid())), Layout);

  internal static readonly WireCall<(Guid Lease, Guid WriteId, int Number), (BlobExtentLocation[] Extents, IReadOnlyList<long> Volumes)>
      DownloadPart = new(Service, WireBlobs.DownloadPart,
          new WireFields<(Guid Lease, Guid WriteId, int Number)>(static (writer, part) =>
          {
            writer.WriteGuid(part.Lease);
            writer.WriteGuid(part.WriteId);
            writer.WriteVarUInt((ulong)part.Number);
          }, static (ref FormatReader reader) => (reader.ReadGuid(), reader.ReadGuid(), reader.ReadInt())),
          new WireFields<(BlobExtentLocation[] Extents, IReadOnlyList<long> Volumes)>(
              static (writer, layout) => WireBlobLayouts.WritePartLayout(writer, layout.Extents, layout.Volumes), static (ref FormatReader reader) =>
              {
                var (extents, volumes) = WireBlobLayouts.ReadPartLayout(reader.ReadRest());
                return (extents, volumes);
              }));

  /// <summary>Renews a download's lease on the versions and volumes it reads.</summary>
  internal static readonly WireCall<(Guid Lease, IReadOnlyList<Guid> Versions, IReadOnlyList<long> Volumes), ValueTuple> LeaseDownload = new(
      WireBlobs.ControlService, WireBlobs.LeaseDownload,
      new WireFields<(Guid Lease, IReadOnlyList<Guid> Versions, IReadOnlyList<long> Volumes)>(static (writer, lease) =>
      {
        writer.WriteGuid(lease.Lease);
        writer.WriteGuids(lease.Versions);
        writer.WriteLongs(lease.Volumes);
      }, static (ref FormatReader reader) =>
      {
        var lease = reader.ReadGuid();
        var versions = reader.ReadGuids();
        return (lease, versions, reader.ReadLongs());
      }), Fields.None);

  internal static readonly WireCall<Guid, ValueTuple> ReleaseDownload = new(WireBlobs.ControlService, WireBlobs.ReleaseDownload, Fields.Guid, Fields.None);

  internal static readonly WireCall<(BlobUploadOptions Options, string Checksum, ReadOnlyMemory<byte> Content), BlobStage> Stage = new(Service,
      WireBlobs.Stage,
      new WireFields<(BlobUploadOptions Options, string Checksum, ReadOnlyMemory<byte> Content)>(static (writer, stage) =>
      {
        WireBlobs.WriteUploadOptions(writer, stage.Options);
        writer.WriteString(stage.Checksum);
        writer.WriteBytes(stage.Content.Span);
      }, static (ref FormatReader reader) => (WireBlobs.ReadUploadOptions(ref reader), reader.ReadString(), reader.ReadBytes())),
      new WireFields<BlobStage>(WireBlobs.WriteStage, static (ref FormatReader reader) => WireBlobs.ReadStage(reader.ReadRest())),
      content: static x => x.Content, withContent: static (x, bytes) => x with { Content = bytes });

  internal static readonly WireCall<Guid, BlobProperties> HeadStage = new(Service, WireBlobs.HeadStage, Fields.Guid, Properties);

  internal static readonly WireCall<(Guid Id, long Offset, long Length, BlobConditions Conditions, Guid Lease), BlobLayout> DownloadStage = new(Service,
      WireBlobs.DownloadStage,
      new WireFields<(Guid Id, long Offset, long Length, BlobConditions Conditions, Guid Lease)>(static (writer, download) =>
      {
        writer.WriteGuid(download.Id);
        writer.WriteLong(download.Offset);
        writer.WriteLong(download.Length);
        WireBlobs.WriteConditions(writer, download.Conditions);
        writer.WriteGuid(download.Lease);
      }, static (ref FormatReader reader) => (reader.ReadGuid(), reader.ReadLong(), reader.ReadLong(), WireBlobs.ReadConditions(ref reader),
          reader.ReadGuid())), Layout);

  // Versions.

  internal static readonly WireCall<(string Name, string VersionTag), BlobProperties> HeadVersion = new(Service, WireBlobs.HeadVersion, Fields.Names, Properties);

  internal static readonly WireCall<(string Prefix, string Token, int PageSize), (IReadOnlyList<BlobVersionItem> Items, string Token)> ListVersions = new(
      Service, WireBlobs.ListVersions,
      new WireFields<(string Prefix, string Token, int PageSize)>(static (writer, list) =>
      {
        writer.WriteString(list.Prefix);
        writer.WriteString(list.Token);
        writer.WriteVarUInt((ulong)list.PageSize);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), reader.ReadInt())),
      new WireFields<(IReadOnlyList<BlobVersionItem> Items, string Token)>(static (writer, page) => WireBlobs.WriteVersions(writer, page.Items, page.Token),
          static (ref FormatReader reader) => WireBlobs.ReadVersions(reader.ReadRest())));

  internal static readonly WireCall<(string Name, string VersionTag, BlobConditions Conditions), BlobProperties> RestoreVersion = new(Service,
      WireBlobs.RestoreVersion,
      new WireFields<(string Name, string VersionTag, BlobConditions Conditions)>(static (writer, restore) =>
      {
        writer.WriteString(restore.Name);
        writer.WriteString(restore.VersionTag);
        WireBlobs.WriteConditions(writer, restore.Conditions);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString(), WireBlobs.ReadConditions(ref reader))), Properties);

  internal static readonly WireCall<(string Name, string VersionTag), bool> DeleteVersion = new(Service, WireBlobs.DeleteVersion, Fields.Names,
      Fields.Flag);

  // Uploads in parts.

  /// <summary>Begins an upload in parts of a blob, or for a null name of a staged blob.</summary>
  internal static readonly WireCall<(string Name, BlobUploadOptions Options, bool Ephemeral), BlobUploadInfo> BeginUpload = new(Service,
      WireBlobs.BeginUpload,
      new WireFields<(string Name, BlobUploadOptions Options, bool Ephemeral)>(static (writer, begin) =>
      {
        writer.WriteString(begin.Name);
        WireBlobs.WriteUploadOptions(writer, begin.Options);
        writer.WriteBool(begin.Ephemeral);
      }, static (ref FormatReader reader) => (reader.ReadString(), WireBlobs.ReadUploadOptions(ref reader), reader.ReadBool())), Upload);

  internal static readonly WireCall<string, BlobUploadInfo> GetUpload = new(Service, WireBlobs.GetUpload, UploadId, Upload);

  internal static readonly WireCall<string, IReadOnlyList<BlobPart>> UploadParts = new(Service, WireBlobs.UploadParts, UploadId,
      new WireFields<IReadOnlyList<BlobPart>>(WireBlobs.WriteParts, WireBlobs.ReadParts));

  /// <summary>Completes an upload with its parts, or with every part for none named, and with other metadata than it began with unless they are null.</summary>
  internal static readonly WireCall<(string Upload, IReadOnlyList<int> Parts, IReadOnlyDictionary<string, string> Metadata), (BlobProperties Properties, long ExpiresTicks)> CompleteUpload = new(
      Service, WireBlobs.CompleteUpload,
      new WireFields<(string Upload, IReadOnlyList<int> Parts, IReadOnlyDictionary<string, string> Metadata)>(static (writer, complete) =>
      {
        writer.WriteString(complete.Upload);
        WriteReplacement(writer, complete.Metadata);
        writer.WriteBool(complete.Parts == null);
        if (complete.Parts == null)
          return;
        writer.WriteVarUInt((ulong)complete.Parts.Count);
        for (var i = 0; i < complete.Parts.Count; ++i)
          writer.WriteVarUInt((ulong)complete.Parts[i]);
      }, static (ref FormatReader reader) =>
      {
        var upload = reader.ReadString();
        var metadata = ReadReplacement(ref reader);
        int[] numbers = null;
        if (!reader.ReadBool())
        {
          numbers = new int[reader.ReadCount()];
          for (var index = 0; index < numbers.Length; ++index)
            numbers[index] = reader.ReadInt();
        }
        return (upload, numbers, metadata);
      }),
      new WireFields<(BlobProperties Properties, long ExpiresTicks)>(WireBlobs.WriteCompleted,
          static (ref FormatReader reader) => WireBlobs.ReadCompleted(reader.ReadRest())));

  internal static readonly WireCall<string, ValueTuple> AbortUpload = new(Service, WireBlobs.AbortUpload, UploadId, Fields.None);

  internal static readonly WireCall<(string Prefix, string Token), (IReadOnlyList<BlobUploadItem> Items, string Token)> ListUploads = new(Service,
      WireBlobs.ListUploads, Fields.Names,
      new WireFields<(IReadOnlyList<BlobUploadItem> Items, string Token)>(static (writer, page) => WireBlobs.WriteUploadItems(writer, page.Items, page.Token),
          static (ref FormatReader reader) => WireBlobs.ReadUploadItems(reader.ReadRest())));

  static readonly WireFields<(string Upload, byte[] Target, int Number)> PartOf = new(static (writer, part) =>
  {
    writer.WriteString(part.Upload);
    writer.WriteBytes(part.Target);
    writer.WriteVarUInt((ulong)part.Number);
  }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadBytes().ToArray(), reader.ReadInt()));

  internal static readonly WireCall<(string Upload, byte[] Target, int Number, string Checksum, ReadOnlyMemory<byte> Content), BlobPart> PutPart = new(
      Service, WireBlobs.PutPart,
      new WireFields<(string Upload, byte[] Target, int Number, string Checksum, ReadOnlyMemory<byte> Content)>(static (writer, put) =>
      {
        writer.WriteString(put.Upload);
        writer.WriteBytes(put.Target);
        writer.WriteVarUInt((ulong)put.Number);
        writer.WriteString(put.Checksum);
        writer.WriteBytes(put.Content.Span);
      }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadBytes().ToArray(), reader.ReadInt(), reader.ReadString(), reader.ReadBytes())), Part,
      content: static x => x.Content, withContent: static (x, bytes) => x with { Content = bytes });

  /// <summary>Begins a part in pieces, and replies with the id of the write the connection holds.</summary>
  internal static readonly WireCall<(string Upload, byte[] Target, int Number), long> BeginPart = new(Service, WireBlobs.BeginPart, PartOf, Fields.Id);

  // Writes in pieces, which target the write the connection holds by its id.

  internal static readonly WireCall<(long Offset, ReadOnlyMemory<byte> Content), ValueTuple> AppendPiece = new(Service, WireBlobs.AppendPiece,
      new WireFields<(long Offset, ReadOnlyMemory<byte> Content)>(static (writer, piece) =>
      {
        writer.WriteLong(piece.Offset);
        writer.WriteBytes(piece.Content.Span);
      }, static (ref FormatReader reader) => (reader.ReadLong(), reader.ReadBytes())), Fields.None,
      content: static x => x.Content, withContent: static (x, bytes) => x with { Content = bytes });

  static readonly WireFields<(long Length, string Checksum)> Commit = new(static (writer, commit) =>
  {
    writer.WriteLong(commit.Length);
    writer.WriteString(commit.Checksum);
  }, static (ref FormatReader reader) => (reader.ReadLong(), reader.ReadString()));

  internal static readonly WireCall<(long Length, string Checksum), BlobPart> CommitPart = new(Service, WireBlobs.CommitPart, Commit, Part);

  internal static readonly WireCall<(long Length, string Checksum), BlobProperties> CommitAppend = new(Service, WireBlobs.CommitAppend, Commit,
      Properties);

  /// <summary>Ends a write in pieces the connection holds, by its id, which names no container: a write the principal may no longer make still ends.</summary>
  internal static readonly WireCall<long, ValueTuple> AbortPieces = new(Service, WireBlobs.AbortPieces, Fields.Id, Fields.None);
}
