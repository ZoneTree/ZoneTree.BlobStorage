using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using PureGate.Socket.Protocol;

namespace ZoneTree.BlobStorage.Protocol;

internal static class WireBlobs
{
  // Control characters are forbidden in account and permission names.
  internal const string AnonymousNode = "\u0001anonymous";
  internal const string Service = "zonetree.blob.v1";
  internal const string UploadService = "zonetree.blob.upload.v1";
  internal const string ReadUploadBody = "blob.upload.read";
  internal const string ControlService = "zonetree.blob.control.v1";

  // Match ZoneTree.Sql's message envelope. Large blobs travel in pieces or extent streams.
  internal const int MaxMessageBytes = 128 * 1024 * 1024;
  internal const int MaxPayloadBytes = MaxMessageBytes - 4096;

  // The client produces upload streams and the server produces download streams.
  internal static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(120);

  // Both ends need the same map. The client reserves send credits and the server
  // reserves workers, so queued appends cannot block the writer holding the turn.
  internal static readonly IReadOnlyList<SocketHandlerLane> HandlerLanes =
  [
    new(Service, AppendPiece, 16),
    new(UploadService, AppendPiece, 16),
    new(Service, CommitAppend, 16),
    new(Service, AbortPieces, 16),
    new(ControlService, null, 16)
  ];

  internal const string CreateContainer = "blob.container.create";
  internal const string GetContainer = "blob.container.get";
  internal const string GetOrCreateContainer = "blob.container.get_or_create";
  internal const string DeleteContainer = "blob.container.delete";
  internal const string ListContainers = "blob.container.list";
  internal const string ContainerProperties = "blob.container.properties";
  internal const string Put = "blob.put";
  internal const string PutMany = "blob.put.many";
  internal const string Head = "blob.head";
  internal const string Delete = "blob.delete";
  internal const string DeleteMany = "blob.delete.many";
  internal const string List = "blob.list";
  internal const string BeginUpload = "blob.upload.begin";
  internal const string GetUpload = "blob.upload.get";
  internal const string UploadParts = "blob.upload.parts";
  internal const string CompleteUpload = "blob.upload.complete";
  internal const string AbortUpload = "blob.upload.abort";
  internal const string ListUploads = "blob.upload.list";
  internal const string PutPart = "blob.part.put";
  internal const string BeginPart = "blob.part.begin";
  internal const string AppendPiece = "blob.piece.append";
  internal const string CommitPart = "blob.part.commit";
  internal const string AbortPieces = "blob.piece.abort";
  internal const string Download = "blob.download";
  internal const string DownloadMany = "blob.download.many";
  internal const string DownloadPart = "blob.download.part";
  internal const string LeaseDownload = "blob.download.lease";
  internal const string ReleaseDownload = "blob.download.release";
  internal const string ReadExtent = "blob.extent.read";
  internal const string ContainerStatistics = "blob.stats.container";
  internal const string ServerStatistics = "blob.stats.server";
  internal const string Stage = "blob.stage.put";
  internal const string HeadStage = "blob.stage.head";
  internal const string DownloadStage = "blob.stage.download";
  internal const string SetVersioning = "blob.versioning.set";
  internal const string SetQuota = "blob.quota.set";
  internal const string SetRetention = "blob.retention.set";
  internal const string GetPermissions = "blob.permissions.get";
  internal const string SetPermissions = "blob.permissions.set";
  internal const string HeadVersion = "blob.version.head";
  internal const string ListVersions = "blob.versions.list";
  internal const string RestoreVersion = "blob.version.restore";
  internal const string DeleteVersion = "blob.version.delete";
  internal const string SetMetadata = "blob.metadata.set";
  internal const string Copy = "blob.copy";
  internal const string Rename = "blob.rename";
  internal const string Append = "blob.append";
  internal const string BeginAppend = "blob.append.begin";
  internal const string CommitAppend = "blob.append.commit";

  /// <summary>The most bytes one request of an upload carries.</summary>
  internal const int MaximumPieceBytes = 4 * 1024 * 1024;

  /// <summary>
  /// The most bytes of a blob a download's first reply carries. Smaller ranges take one exchange with the server.
  /// Larger ones take a lease and stream their extents.
  /// </summary>
  internal const int MaximumReplyBytes = 256 * 1024;

  /// <summary>
  /// The bytes after which one reply of a batch download ends, whose last blob can pass them, and the most bytes the
  /// entries of a batch upload's request take.
  /// </summary>
  internal const int BatchBytes = 4 * 1024 * 1024;

  /// <summary>The most blobs one request of a batch download, upload or delete names.</summary>
  internal const int MaximumBatchNames = 4096;

  /// <summary>The most bytes of a blob a batch upload's request carries. A larger blob takes an upload of its own.</summary>
  internal const int MaximumBatchedBytes = 256 * 1024;

  /// <summary>
  /// The most bytes a blob's entry takes in a batch download's reply: its bytes, and room for the longest properties an
  /// upload may give. A blob whose entry is longer takes a download of its own.
  /// </summary>
  internal const int MaximumEntryBytes = MaximumReplyBytes + 96 * 1024;

  /// <summary>What a batch download's reply says of a blob: its properties and bytes follow.</summary>
  internal const byte BatchedBytes = 0;

  /// <summary>No blob has the name.</summary>
  internal const byte BatchedMissing = 1;

  /// <summary>The blob takes a download of its own: it is large, made of parts, or failed to read.</summary>
  internal const byte BatchedSeparately = 2;

  /// <summary>The most uploads a page of their listing holds.</summary>
  internal const int UploadPageSize = 1000;

  /// <summary>A checksum of a blob's bytes as requests and properties carry it: 16 hexadecimal digits.</summary>
  internal static string ChecksumText(ulong checksum) => checksum.ToString("x16", CultureInfo.InvariantCulture);

  /// <summary>The checksum of a blob made of parts as its properties carry it: the checksum of its parts' checksums, and their count.</summary>
  internal static string ChecksumText(ulong checksum, int parts)
      => ChecksumText(checksum) + "-" + parts.ToString(CultureInfo.InvariantCulture);

  /// <summary>The checksum of a blob made of parts: of its parts' checksums, each as eight little-endian bytes, in order.</summary>
  internal static ulong PartsChecksum(IEnumerable<ulong> parts)
  {
    var hash = new XxHash3();
    Span<byte> bytes = stackalloc byte[sizeof(ulong)];
    foreach (var part in parts)
    {
      BinaryPrimitives.WriteUInt64LittleEndian(bytes, part);
      hash.Append(bytes);
    }
    return hash.GetCurrentHashAsUInt64();
  }

  /// <summary>
  /// The checksum of an append blob after one more append: of the checksum before it and the append's checksum, each
  /// as eight little-endian bytes; zero before the first append. Each append extends it without reading the others.
  /// </summary>
  internal static ulong ChainChecksum(ulong before, ulong append)
  {
    Span<byte> bytes = stackalloc byte[2 * sizeof(ulong)];
    BinaryPrimitives.WriteUInt64LittleEndian(bytes, before);
    BinaryPrimitives.WriteUInt64LittleEndian(bytes[sizeof(ulong)..], append);
    return XxHash3.HashToUInt64(bytes);
  }

  /// <summary>The checksum of an append blob: its appends' checksums chained in order, from zero.</summary>
  internal static ulong AppendsChecksum(IEnumerable<ulong> appends)
  {
    var checksum = 0UL;
    foreach (var append in appends)
      checksum = ChainChecksum(checksum, append);
    return checksum;
  }

  /// <summary>Checks the checksum of a blob's bytes against the one a request or properties gave.</summary>
  /// <exception cref="BlobCorruptionException">The checksums differ.</exception>
  internal static void ExpectChecksum(string name, string expected, ulong actual)
  {
    Span<char> text = stackalloc char[16];
    actual.TryFormat(text, out var length, "x16", CultureInfo.InvariantCulture);
    if (!text[..length].SequenceEqual(expected))
      throw new BlobCorruptionException($"The bytes of blob '{name}' have the checksum {text[..length]}, not {expected ?? "none"}.");
  }

  internal static void WriteContainer(FormatWriter writer, (long Id, string Name) container)
  {
    writer.WriteLong(container.Id);
    writer.WriteString(container.Name);
  }

  internal static (long Id, string Name) ReadContainer(ref FormatReader reader)
      => (reader.ReadLong(), reader.ReadString());

  internal static void WriteConditions(FormatWriter writer, BlobConditions conditions)
  {
    writer.WriteBool(conditions != null);
    if (conditions == null)
      return;
    writer.WriteString(conditions.IfMatch);
    writer.WriteString(conditions.IfNoneMatch);
  }

  internal static BlobConditions ReadConditions(ref FormatReader reader)
      => reader.ReadBool() ? new BlobConditions(reader.ReadString(), reader.ReadString()) : null;

  internal static void WriteUploadOptions(FormatWriter writer, BlobUploadOptions options)
  {
    writer.WriteString(options?.ContentType);
    writer.WriteStringMap(options?.Metadata);
    WriteConditions(writer, options?.Conditions);
  }

  /// <summary>The most bytes upload options take: the content type, the metadata and the conditions.</summary>
  internal static long MostBytes(BlobUploadOptions options)
      => FormatBytes.MostBytes(options?.ContentType) + FormatBytes.MostBytes(options?.Metadata) + 1 +
          (options?.Conditions is { } conditions ? FormatBytes.MostBytes(conditions.IfMatch) + FormatBytes.MostBytes(conditions.IfNoneMatch) : 0);

  internal static BlobUploadOptions ReadUploadOptions(ref FormatReader reader)
      => new() { ContentType = reader.ReadString(), Metadata = reader.ReadStringMap(), Conditions = ReadConditions(ref reader) };

  internal static void WriteProperties(FormatWriter writer, BlobProperties properties)
  {
    writer.WriteString(properties.Container);
    writer.WriteString(properties.Name);
    writer.WriteString(properties.Reference?.Id);
    writer.WriteLong(properties.Size);
    writer.WriteString(properties.VersionTag);
    writer.WriteString(properties.ContentType);
    writer.WriteString(properties.Checksum);
    writer.WriteLong(properties.CreatedAt.UtcTicks);
    writer.WriteLong(properties.LastModified.UtcTicks);
    writer.WriteStringMap(properties.Metadata);
    writer.WriteBool(properties.IsAppendBlob);
  }

  internal static BlobProperties ReadProperties(ref FormatReader reader) => ReadProperties(ref reader, null, null);

  /// <summary>Reads properties, with the names their reader knows for those they were written without.</summary>
  internal static BlobProperties ReadProperties(ref FormatReader reader, string container, string name)
  {
    container = reader.ReadString() ?? container;
    name = reader.ReadString() ?? name;
    var reference = reader.ReadString();
    return new BlobProperties(container, name, reader.ReadLong(), reader.ReadString(), reader.ReadString(),
        reader.ReadString(), new DateTimeOffset(reader.ReadLong(), TimeSpan.Zero), new DateTimeOffset(reader.ReadLong(), TimeSpan.Zero),
        reader.ReadStringMap())
    {
      Reference = reference == null ? null : new BlobReference(container, reference),
      IsAppendBlob = reader.ReadBool()
    };
  }

  /// <summary>A page of versions: varint count, count times (string name, string version tag, long size, string content type or null, long ticks modified, bool current, bool delete marker), string token or null.</summary>
  internal static void WriteVersions(FormatWriter writer, IReadOnlyList<BlobVersionItem> items, string token)
  {
    writer.WriteVarUInt((ulong)items.Count);
    for (var i = 0; i < items.Count; ++i)
    {
      var item = items[i];
      writer.WriteString(item.Name);
      writer.WriteString(item.VersionTag);
      writer.WriteLong(item.Size);
      writer.WriteString(item.ContentType);
      writer.WriteLong(item.LastModified.UtcTicks);
      writer.WriteBool(item.IsCurrent);
      writer.WriteBool(item.IsDeleteMarker);
    }
    writer.WriteString(token);
  }

  internal static (IReadOnlyList<BlobVersionItem> Items, string Token) ReadVersions(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var items = new BlobVersionItem[reader.ReadCount()];
    for (var index = 0; index < items.Length; ++index)
      items[index] = new BlobVersionItem(reader.ReadString(), reader.ReadString(), reader.ReadLong(), reader.ReadString(),
          new DateTimeOffset(reader.ReadLong(), TimeSpan.Zero), reader.ReadBool(), reader.ReadBool());
    var token = reader.ReadString();
    reader.EnsureEnd();
    return (items, token);
  }

  /// <summary>A staged blob: its properties, which hold its reference, and long ticks it expires.</summary>
  internal static void WriteStage(FormatWriter writer, BlobStage stage)
  {
    WriteProperties(writer, stage.Properties);
    writer.WriteLong(stage.ExpiresAt.UtcTicks);
  }

  internal static BlobStage ReadStage(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var properties = ReadProperties(ref reader);
    var expires = new DateTimeOffset(reader.ReadLong(), TimeSpan.Zero);
    reader.EnsureEnd();
    return new BlobStage(properties.Reference ?? throw new InvalidDataException("A stage has no reference."), properties, expires);
  }

  internal static BlobProperties ReadProperties(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var properties = ReadProperties(ref reader);
    reader.EnsureEnd();
    return properties;
  }

  internal static void WriteListing(FormatWriter writer, BlobListing listing)
  {
    writer.WriteVarUInt((ulong)listing.Blobs.Count);
    for (var i = 0; i < listing.Blobs.Count; ++i)
    {
      var item = listing.Blobs[i];
      writer.WriteString(item.Name);
      writer.WriteLong(item.Size);
      writer.WriteString(item.VersionTag);
      writer.WriteString(item.ContentType);
      writer.WriteLong(item.LastModified.UtcTicks);
    }
    writer.WriteStrings(listing.Prefixes);
    writer.WriteString(listing.ContinuationToken);
  }

  internal static BlobListing ReadListing(ref FormatReader reader)
  {
    var items = new BlobItem[reader.ReadCount()];
    for (var index = 0; index < items.Length; ++index)
      items[index] = new BlobItem(reader.ReadString(), reader.ReadLong(), reader.ReadString(), reader.ReadString(),
          new DateTimeOffset(reader.ReadLong(), TimeSpan.Zero));
    return new BlobListing(items, reader.ReadStrings(), reader.ReadString());
  }

  internal static void WriteContainerStatistics(FormatWriter writer, BlobContainerStatistics statistics)
  {
    writer.WriteString(statistics.Container);
    writer.WriteLong(statistics.Blobs);
    writer.WriteLong(statistics.Bytes);
    writer.WriteLong(statistics.StoredBytes);
    writer.WriteLong(statistics.BytesWritten);
    writer.WriteLong(statistics.BytesRead);
    writer.WriteLong(statistics.Uploads);
    writer.WriteLong(statistics.Downloads);
    writer.WriteLong(statistics.Deletes);
    writer.WriteLong(statistics.Versions);
    writer.WriteLong(statistics.VersionBytes);
    writer.WriteLong(statistics.UploadBytes);
  }

  internal static BlobContainerStatistics ReadContainerStatistics(ref FormatReader reader)
      => new(reader.ReadString(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(),
          reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong());

  internal static void WriteServerStatistics(FormatWriter writer, BlobServerStatistics stats)
  {
    writer.WriteVarUInt((ulong)stats.Containers);
    writer.WriteLong(stats.Blobs);
    writer.WriteLong(stats.Bytes);
    writer.WriteLong(stats.StoredBytes);
    writer.WriteLong(stats.BytesWritten);
    writer.WriteLong(stats.BytesRead);
  }

  internal static BlobServerStatistics ReadServerStatistics(ref FormatReader reader)
      => new(reader.ReadInt(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong(), reader.ReadLong());

  internal static void WriteContainerProperties(FormatWriter writer, BlobContainerProperties properties)
  {
    writer.WriteString(properties.Name);
    writer.WriteBool(properties.ExcludedFromBackups);
    writer.WriteBool(properties.Versioning);
    WriteQuota(writer, properties.Quota);
    WriteRetention(writer, properties.Retention);
  }

  internal static BlobContainerProperties ReadContainerProperties(ref FormatReader reader)
      => new(reader.ReadString(), reader.ReadBool(), reader.ReadBool(), ReadQuota(ref reader), ReadRetention(ref reader));

  internal static void WriteQuota(FormatWriter writer, BlobContainerQuota quota)
  {
    writer.WriteBool(quota != null);
    if (quota == null)
      return;
    writer.WriteLong(quota.MaximumBytes ?? -1);
    writer.WriteLong(quota.MaximumBlobs ?? -1);
  }

  /// <exception cref="ArgumentOutOfRangeException">A bound is negative but -1.</exception>
  internal static BlobContainerQuota ReadQuota(ref FormatReader reader)
  {
    if (!reader.ReadBool())
      return null;
    var quota = new BlobContainerQuota { MaximumBytes = Bound(reader.ReadLong()), MaximumBlobs = Bound(reader.ReadLong()) };
    quota.Validate();
    return quota;
  }

  /// <remarks>A retention without a rule is written as none.</remarks>
  internal static void WriteRetention(FormatWriter writer, BlobContainerRetention retention)
  {
    var rules = retention is { IsEmpty: false };
    writer.WriteBool(rules);
    if (!rules)
      return;
    writer.WriteLong(retention.MaximumVersions ?? -1);
    writer.WriteLong(retention.MaximumVersionAge?.Ticks ?? -1);
    writer.WriteLong(retention.MaximumUploadIdleTime?.Ticks ?? -1);
    writer.WriteVarUInt((ulong)retention.Expiration.Count);
    foreach (var rule in retention.Expiration)
    {
      writer.WriteString(rule.Prefix);
      writer.WriteLong(rule.MaximumAge.Ticks);
    }
  }

  /// <exception cref="ArgumentException">A rule is out of its range and not -1, or an expiration rule is not valid.</exception>
  internal static BlobContainerRetention ReadRetention(ref FormatReader reader)
  {
    if (!reader.ReadBool())
      return null;
    var retention = new BlobContainerRetention
    {
      MaximumVersions = Bound(reader.ReadLong()),
      MaximumVersionAge = Time(Bound(reader.ReadLong())),
      MaximumUploadIdleTime = Time(Bound(reader.ReadLong()))
    };
    var expiration = new BlobExpirationRule[reader.ReadCount(BlobContainerRetention.MaximumExpirationRules)];
    for (var index = 0; index < expiration.Length; ++index)
      expiration[index] = new() { Prefix = reader.ReadString(), MaximumAge = new TimeSpan(reader.ReadLong()) };
    retention = retention with { Expiration = expiration };
    retention.Validate();
    return retention;
  }

  static TimeSpan? Time(long? ticks) => ticks is { } value ? new TimeSpan(value) : null;

  static long? Bound(long value) => value == -1 ? null : value;

  internal static void WritePart(FormatWriter writer, BlobPart part)
  {
    writer.WriteVarUInt((ulong)part.Number);
    writer.WriteLong(part.Size);
    writer.WriteString(part.Checksum);
  }

  internal static BlobPart ReadPart(ref FormatReader reader) => new(reader.ReadInt(), reader.ReadLong(), reader.ReadString());

  internal static BlobPart ReadPart(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var part = ReadPart(ref reader);
    reader.EnsureEnd();
    return part;
  }

  internal static void WriteParts(FormatWriter writer, IReadOnlyList<BlobPart> parts)
  {
    writer.WriteVarUInt((ulong)parts.Count);
    for (var i = 0; i < parts.Count; ++i)
      WritePart(writer, parts[i]);
  }

  internal static IReadOnlyList<BlobPart> ReadParts(ref FormatReader reader)
  {
    var parts = new BlobPart[reader.ReadCount()];
    for (var index = 0; index < parts.Length; ++index)
      parts[index] = ReadPart(ref reader);
    return parts;
  }

  internal static void WriteUpload(FormatWriter writer, BlobUploadInfo upload)
  {
    writer.WriteString(upload.Id);
    writer.WriteString(upload.Name);
    writer.WriteBytes(upload.Target);
    writer.WriteLong(upload.StartedTicks);
    writer.WriteStringMap(upload.Metadata);
  }

  internal static BlobUploadInfo ReadUpload(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var upload = new BlobUploadInfo(reader.ReadString(), reader.ReadString(), reader.ReadBytes().ToArray(), reader.ReadLong(),
        reader.ReadStringMap());
    reader.EnsureEnd();
    return upload;
  }

  /// <summary>The blob an upload in parts completed: its properties, and for a staged blob long ticks it expires, else zero.</summary>
  internal static void WriteCompleted(FormatWriter writer, (BlobProperties Properties, long ExpiresTicks) completed)
  {
    WriteProperties(writer, completed.Properties);
    writer.WriteLong(completed.ExpiresTicks);
  }

  internal static (BlobProperties Properties, long ExpiresTicks) ReadCompleted(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var properties = ReadProperties(ref reader);
    var expires = reader.ReadLong();
    reader.EnsureEnd();
    return (properties, expires);
  }

  internal static void WriteUploadItems(FormatWriter writer, IReadOnlyList<BlobUploadItem> items, string token)
  {
    writer.WriteVarUInt((ulong)items.Count);
    for (var i = 0; i < items.Count; ++i)
    {
      var item = items[i];
      writer.WriteString(item.Id);
      writer.WriteString(item.Name);
      writer.WriteLong(item.StartedAt.UtcTicks);
    }
    writer.WriteString(token);
  }

  internal static (IReadOnlyList<BlobUploadItem> Items, string Token) ReadUploadItems(ReadOnlyMemory<byte> payload)
  {
    var reader = new FormatReader(payload);
    var items = new BlobUploadItem[reader.ReadCount()];
    for (var index = 0; index < items.Length; ++index)
      items[index] = new BlobUploadItem(reader.ReadString(), reader.ReadString(), new DateTimeOffset(reader.ReadLong(), TimeSpan.Zero));
    var token = reader.ReadString();
    reader.EnsureEnd();
    return (items, token);
  }
}

internal sealed record BlobUploadInfo(string Id, string Name, byte[] Target, long StartedTicks, IReadOnlyDictionary<string, string> Metadata);
