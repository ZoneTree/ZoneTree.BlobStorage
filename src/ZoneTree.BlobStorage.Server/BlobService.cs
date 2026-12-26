using System.Buffers;
using System.Buffers.Binary;
using PureGate.Socket.Protocol;
using static ZoneTree.BlobStorage.Protocol.WireBlobCalls;

namespace ZoneTree.BlobStorage.Server;

internal enum BlobTarget { None, Named, Store, Write }

internal readonly record struct BlobRequest(BlobSession Session, string Name, BlobContainerStore Store, (long Id, BlobPieceWriter Writer) Write);

/// <summary>An operation the server answers, and the counts of its requests.</summary>
internal sealed record BlobOperation(string Name, Func<BlobSession, SocketRequest, CancellationToken, ValueTask<SocketResponse>> Invoke)
{
  internal readonly OperationCounts Counts = new(Name);
}

internal sealed class BlobService
{
  readonly BlobDatabase database;
  readonly Dictionary<(string Service, string Name), BlobOperation> operations = new();
  readonly BlobOperation unknown = new("unknown", static (_, _, _) =>
      ValueTask.FromResult(SocketResponse.Failed(SocketProtocolError.UnsupportedOperation, "Unknown blob request.")));

  internal BlobOperation Drain { get; }

  /// <summary>The counts of every operation, those of the names the server does not know under one.</summary>
  internal IEnumerable<OperationCounts> Counts => operations.Values.Append(unknown).Distinct().Select(static operation => operation.Counts);

  internal BlobService(BlobDatabase database, BlobUsers users, Func<BlobSession, SocketRequest, Task<SocketResponse>> drain)
  {
    this.database = database;
    Drain = new(WireBlobCalls.Drain.Name, (session, request, _) => new(drain(session, request)));
    operations.Add((WireBlobCalls.Drain.Service, WireBlobCalls.Drain.Name), Drain);
    foreach (var stream in new[] { WireBlobs.ReadExtent, WireBlobs.DownloadMany, WireBackups.ReadRecords, WireBackups.ReadPiece })
      operations.Add((WireBlobs.Service, stream), new(stream, unknown.Invoke));
    Serve(WireMaintenance.Status, BlobTarget.None, null, (request, _, token) => request.Session.Admin
        ? database.Maintenance.StatusAsync(token) : throw new UnauthorizedAccessException("Maintenance requires administrator access."));
    ServeStep(WireMaintenance.Execute, BlobTarget.None, null, (request, operation, token) => request.Session.Admin
        ? database.Maintenance.ExecuteAsync(operation, token) : throw new UnauthorizedAccessException("Maintenance requires administrator access."));
    Serve(WireUsers.List, BlobTarget.None, null, (request, _, token) => users.ListAsync(request.Session, token));
    Serve(WireUsers.Change, BlobTarget.None, null, (request, change, token) => users.ChangeAsync(request.Session, change, token));
    Serve(CreateContainer, BlobTarget.None, null, async (request, creation, token) =>
    {
      var item = await database.CreateAsync(request.Session, creation.Name, false, creation.ExcludedFromBackups,
          new(creation.Versioning, creation.Quota, creation.Retention), creation.Permissions, token).ConfigureAwait(false);
      return (item.Id, item.Name);
    });
    Serve(GetOrCreateContainer, BlobTarget.None, null, async (request, creation, token) =>
    {
      var item = await database.CreateAsync(request.Session, creation.Name, true, creation.ExcludedFromBackups,
          new(creation.Versioning, creation.Quota, creation.Retention), creation.Permissions, token).ConfigureAwait(false);
      return (item.Id, item.Name);
    });
    ServeStep(SyncWal, BlobTarget.None, null, (request, _, token) => request.Session.Principal != null
        ? database.Maintenance.SyncWalAsync(token) : throw new UnauthorizedAccessException("Sync requires a login."));
    Serve(WireBackups.List, BlobTarget.None, null, (request, _, token) => request.Session.Admin
        ? database.Backups.ListAsync(token) : throw new UnauthorizedAccessException("Backups require administrator access."));
    Serve(WireBackups.Execute, BlobTarget.None, null, (request, operation, token) => request.Session.Admin
        ? database.Backups.ExecuteAsync(operation, token) : throw new UnauthorizedAccessException("Backups require administrator access."));
    Serve(WireBackups.Store, BlobTarget.None, null, (request, _, _) =>
    {
      request.Session.DemandBackUp();
      return database.Backups.ReadStoreAsync();
    });
    Serve(WireBackups.Begin, BlobTarget.None, null, async (request, known, token) =>
    {
      request.Session.DemandBackUp();
      var snapshot = await database.Backups.LendAsync(known, request.Session.Principal, token).ConfigureAwait(false);
      request.Session.Hold(snapshot);
      return snapshot.Info;
    });
    Serve(WireBackups.Volumes, BlobTarget.None, null, (request, id, token) =>
    {
      request.Session.DemandBackUp();
      return request.Session.Snapshot(id).ReadVolumesAsync(token);
    });
    ServeStep(WireBackups.End, BlobTarget.None, null, async (request, end, _) =>
    {
      var snapshot = request.Session.Snapshot(end.Snapshot);
      try
      {
        if (end.Completed)
          await snapshot.CompleteAsync(null).ConfigureAwait(false);
      }
      finally { request.Session.Release(snapshot); }
    });
    ServeNow(GetContainer, BlobTarget.Named, BlobPermissions.None, (request, _) => (request.Store.Id, request.Store.Name));
    ServeNow(ContainerProperties, BlobTarget.Named, BlobPermissions.None, (request, _) => database.Get(request.Store.Id).Properties);
    ServeNow(ListContainers, BlobTarget.None, null, (request, _) => database.List(request.Session));
    Serve(DeleteContainer, BlobTarget.Named, null, (request, _, token) => database.DeleteAsync(request.Session, request.Name, token));
    ServeNow(ServerStatistics, BlobTarget.None, null, (request, _) => request.Session.Admin ? database.Statistics() :
        throw new UnauthorizedAccessException("Server statistics require administrator access."));
    ServeNow(GetPermissions, BlobTarget.Store, BlobPermissions.Administer, (request, _) => database.Get(request.Store.Id).Permissions);
    ServeStep(SetPermissions, BlobTarget.Store, BlobPermissions.Administer, (request, permissions, token) =>
        database.UpdateAsync(request.Store.Id, item =>
        {
          request.Session.Demand(item, BlobPermissions.Administer);
          return item with { Permissions = permissions };
        }, token));
    ServeStep(SetVersioning, BlobTarget.Store, BlobPermissions.Administer,
        (request, enabled, token) => request.Store.Versions.SetVersioningAsync(enabled, token));
    ServeStep(SetQuota, BlobTarget.Store, BlobPermissions.Administer, (request, quota, token) => request.Store.Quotas.SetAsync(quota, token));
    ServeStep(SetRetention, BlobTarget.Store, BlobPermissions.Administer,
        (request, retention, token) => request.Store.Retention.SetAsync(retention, token));
    ServeNow(ContainerStatistics, BlobTarget.Store, BlobPermissions.Read, (request, _) => request.Store.Statistics());

    // Blobs.
    Serve(Put, BlobTarget.Store, BlobPermissions.Write,
        (request, put, token) => request.Store.Writes.PutAsync(put.Name, put.Options, put.Checksum, put.Content, token));
    Serve(PutMany, BlobTarget.Store, BlobPermissions.Write,
        (request, put, token) => request.Store.Writes.PutManyAsync(WireUploadEntry.ReadAll(put.Count, put.Entries), token));
    ServeNow(Head, BlobTarget.Store, BlobPermissions.Read, (request, name) => request.Store.Writes.Head(BlobKeys.OfBlob(name)));
    Serve(Delete, BlobTarget.Store, BlobPermissions.Write,
        (request, delete, token) => request.Store.Writes.DeleteAsync(delete.Name, delete.Conditions, token));
    Serve(DeleteMany, BlobTarget.Store, BlobPermissions.Write, (request, blobs, token) => request.Store.Writes.DeleteManyAsync(blobs, token));
    ServeNow(List, BlobTarget.Store, BlobPermissions.Read,
        (request, list) => request.Store.Writes.List(list.Prefix, list.Delimiter, list.PageSize, list.Token));
    // The copy's source is a second container, which the copy checks as it finds it.
    Serve(Copy, BlobTarget.Store, BlobPermissions.Write, (request, copy, token) => request.Store.Copies.CopyAsync(request.Session,
        copy.SourceContainer, copy.SourceName, copy.SourceVersionTag, copy.SourceConditions, copy.Name,
        new BlobUploadOptions { ContentType = copy.ContentType, Metadata = copy.Metadata, Conditions = copy.Conditions }, token));
    Serve(Rename, BlobTarget.Store, BlobPermissions.Write, (request, rename, token) =>
        request.Store.Moves.RenameAsync(rename.Name, rename.NewName, rename.Conditions, rename.DestinationConditions, rename.Metadata, token));
    Serve(Append, BlobTarget.Store, BlobPermissions.Write, (request, append, token) =>
        request.Store.Appends.AppendAsync(append.Name, append.Options, append.ExpectedSize, append.Checksum, append.Content, token));
    Serve(BeginAppend, BlobTarget.Store, BlobPermissions.Write, async (request, append, token) => request.Session.Add(
        await request.Store.Appends.BeginAsync(append.Name, append.Options, append.ExpectedSize, size: 0, token).ConfigureAwait(false)));

    // Downloads.
    ServeNow(Download, BlobTarget.Store, BlobPermissions.Read, (request, download) => request.Store.Downloads.DownloadVersion(download.Name,
        download.VersionTag, download.Offset, download.Length, download.Conditions, download.Lease, request.Session.Activity));
    ServeNow(DownloadPart, BlobTarget.Store, BlobPermissions.Read, (request, part) =>
    {
      var (extents, volumes) = request.Store.Downloads.DownloadPart(part.Lease, part.WriteId, part.Number);
      return (extents, volumes);
    });
    ServeStepNow(LeaseDownload, BlobTarget.Store, BlobPermissions.Read,
        (request, lease) => request.Store.Downloads.TakeLease(lease.Lease, lease.Versions, lease.Volumes));
    ServeStepNow(ReleaseDownload, BlobTarget.Store, BlobPermissions.Read, (request, lease) => request.Store.Downloads.ReleaseLease(lease));

    // Staged blobs.
    Serve(Stage, BlobTarget.Store, BlobPermissions.Write,
        (request, stage, token) => request.Store.Stages.StageAsync(stage.Options, stage.Checksum, stage.Content, token));
    ServeNow(HeadStage, BlobTarget.Store, BlobPermissions.Read, (request, id) => request.Store.Writes.Head(BlobKeys.OfStage(id)));
    ServeNow(DownloadStage, BlobTarget.Store, BlobPermissions.Read, (request, download) => request.Store.Downloads.Download(
        BlobKeys.OfStage(download.Id), download.Offset, download.Length, download.Conditions, download.Lease, request.Session.Activity));
    // Versions.
    ServeNow(HeadVersion, BlobTarget.Store, BlobPermissions.Read, (request, version) => request.Store.Versions.Head(version.Name, version.VersionTag));
    ServeNow(ListVersions, BlobTarget.Store, BlobPermissions.Read, (request, list) =>
    {
      var (items, next) = request.Store.Versions.List(list.Prefix, list.Token, list.PageSize);
      return (items, next);
    });
    Serve(RestoreVersion, BlobTarget.Store, BlobPermissions.Write, (request, restore, token) =>
        request.Store.Versions.RestoreAsync(restore.Name, restore.VersionTag, restore.Conditions, token));
    Serve(DeleteVersion, BlobTarget.Store, BlobPermissions.Write,
        (request, version, token) => request.Store.Versions.DeleteAsync(version.Name, version.VersionTag, token));
    Serve(SetMetadata, BlobTarget.Store, BlobPermissions.Write,
        (request, set, token) => request.Store.Versions.SetMetadataAsync(set.Name, set.VersionTag, set.Metadata, token));

    Serve(BeginUpload, BlobTarget.Store, BlobPermissions.Write, BeginUploadAsync);
    ServeNow(GetUpload, BlobTarget.Store, BlobPermissions.Write, (request, id) =>
    {
      var writeId = UploadIdOf(id);
      return UploadInfo(writeId, request.Store.Uploads.Resume(writeId));
    });
    ServeNow(UploadParts, BlobTarget.Store, BlobPermissions.Write, (request, id) => request.Store.Uploads.Parts(UploadIdOf(id)));
    Serve(CompleteUpload, BlobTarget.Store, BlobPermissions.Write, CompleteUploadAsync);
    ServeStep(AbortUpload, BlobTarget.Store, BlobPermissions.Write, async (request, id, token) =>
    {
      var writeId = UploadIdOf(id);
      await request.Store.Uploads.AbortAsync(writeId, token).ConfigureAwait(false);
      request.Session.EndEphemeral(writeId);
    });
    ServeNow(ListUploads, BlobTarget.Store, BlobPermissions.Write, (request, list) =>
    {
      var (items, next) = request.Store.Uploads.List(list.Prefix, list.Token);
      return (items, next);
    });
    Serve(PutPart, BlobTarget.Store, BlobPermissions.Write, async (request, put, token) =>
    {
      using var part = new BlobPartWriter(database, request.Store.Id, put.Upload, put.Target, put.Number);
      return await part.PutAsync(put.Checksum, put.Content, token).ConfigureAwait(false);
    });
    ServeNow(BeginPart, BlobTarget.Store, BlobPermissions.Write,
        (request, part) => request.Session.Add(new BlobPartWriter(database, request.Store.Id, part.Upload, part.Target, part.Number)));

    // Writes in pieces, which the connection holds.
    ServeStep(AppendPiece, BlobTarget.Write, BlobPermissions.Write,
        (request, piece, token) => request.Write.Writer.AppendAsync(piece.Offset, piece.Content, token));
    Serve(CommitPart, BlobTarget.Write, BlobPermissions.Write, async (request, commit, token) =>
    {
      var part = WriteOf<BlobPartWriter>(request, "a part of an upload");
      try
      {
        return await part.CommitAsync(commit.Length, commit.Checksum, token).ConfigureAwait(false);
      }
      finally
      {
        request.Session.EndUpload(request.Write.Id);
      }
    });
    Serve(CommitAppend, BlobTarget.Write, BlobPermissions.Write, async (request, commit, token) =>
    {
      var append = WriteOf<BlobAppendWriter>(request, "an append");
      try
      {
        return await append.CommitAsync(commit.Length, commit.Checksum, token).ConfigureAwait(false);
      }
      finally
      {
        request.Session.EndUpload(request.Write.Id);
      }
    });
    // A write the principal may no longer make still ends.
    ServeStepNow(AbortPieces, BlobTarget.None, null, (request, id) => request.Session.EndUpload(id));

  }

  /// <summary>The operation a request names, or one that refuses it.</summary>
  internal BlobOperation Find(string service, string name) => operations.GetValueOrDefault((service, name), unknown);

  internal SocketStreamResponse OpenStream(BlobSession session, SocketStreamRequest request, StreamCount count)
  {
    if (request.Service == WireBlobs.Service && request.Operation is WireBackups.ReadRecords or WireBackups.ReadPiece)
      return SocketStreamResponse.Success(new ServedStream(OpenBackup(session, request), session.Activity, count));
    if (request.Service != WireBlobs.Service || request.Operation is not (WireBlobs.ReadExtent or WireBlobs.DownloadMany))
      throw new InvalidOperationException("Unknown stream.");
    var reader = new FormatReader(request.Payload);
    var container = database.Lookup(reader.ReadLong());
    session.Demand(container.Item, BlobPermissions.Read);
    if (request.Operation == WireBlobs.DownloadMany)
    {
      var names = reader.ReadStrings(WireBlobs.MaximumBatchNames);
      reader.EnsureEnd();
      if (names.Contains(null))
        throw new ArgumentNullException(nameof(request), "A batch download names no blob.");
      // The stream reads records as it goes, so it holds the store until it ends.
      return SocketStreamResponse.Success(new BlobBatchStream(container.Store, container.Store.Acquire(), names, session.Activity, count));
    }
    using var lease = container.Store.Acquire();
    var (key, writeId, index, extent, offset, length) = BlobExtentReadRequest.ReadFields(ref reader);
    reader.EnsureEnd();
    return SocketStreamResponse.Success(BlobExtentStream.Open(database.Volumes, container.Item.Id, key, writeId, index, extent, offset, length,
        session.Activity, count));
  }

  static ReadOnlyStream OpenBackup(BlobSession session, SocketStreamRequest request)
  {
    session.DemandBackUp();
    var reader = new FormatReader(request.Payload);
    var snapshot = session.Snapshot(reader.ReadGuid());
    if (request.Operation == WireBackups.ReadPiece)
    {
      var (volume, piece) = (WireBackups.ReadVolume(ref reader), new VolumePiece(reader.ReadLong(), reader.ReadLong()));
      reader.EnsureEnd();
      return snapshot.OpenPiece(volume, piece);
    }
    var hashes = reader.ReadBytes().Span;
    reader.EnsureEnd();
    if (hashes.Length % WireBackups.HashLength != 0)
      throw new InvalidDataException("The list of stored chunks is malformed.");
    var stored = new HashSet<(UInt128, UInt128)>(hashes.Length / WireBackups.HashLength);
    for (; hashes.Length != 0; hashes = hashes[WireBackups.HashLength..])
      stored.Add(Key(hashes));
    return new RecordStream(snapshot.ReadRecords(hash => stored.Contains(Key(hash))));

    static (UInt128, UInt128) Key(ReadOnlySpan<byte> hash)
        => (BinaryPrimitives.ReadUInt128LittleEndian(hash), BinaryPrimitives.ReadUInt128LittleEndian(hash[16..]));
  }

  void Serve<T, R>(WireCall<T, R> call, BlobTarget target, BlobPermissions? required, Func<BlobRequest, T, CancellationToken, Task<R>> handler)
      => Register(call, target, required, (request, fields, token) => new ValueTask<R>(handler(request, fields, token)));

  void Register<T, R>(WireCall<T, R> call, BlobTarget target, BlobPermissions? required, Func<BlobRequest, T, CancellationToken, ValueTask<R>> handler)
  {
    var operation = new BlobOperation(call.Name, async (session, request, token) =>
    {
      var reader = new FormatReader(request.Payload);
      var streamed = request.Service == WireBlobs.UploadService;
      var upload = streamed ? reader.ReadGuid() : default;
      var length = streamed ? reader.ReadInt() : 0;
      var name = target == BlobTarget.Named ? reader.ReadString() : null;
      var id = target is BlobTarget.Store or BlobTarget.Write ? reader.ReadLong() : 0;
      var writer = target == BlobTarget.Write ? session.Writer(id) : null;
      BlobContainerStore store = null;
      if (required.HasValue)
      {
        var entry = target == BlobTarget.Named ? database.Lookup(name) : database.Lookup(writer?.Container ?? id);
        session.Demand(entry.Item, required.Value);
        store = entry.Store;
      }
      using var lease = store?.Acquire();
      // Content is refused before it is received.
      if (call.Content != null)
        store.Core.ThrowUnlessWritable();
      var fields = call.Request.Read(ref reader);
      reader.EnsureEnd();
      var context = new BlobRequest(session, name, store, (id, writer));
      if (!streamed)
      {
        var answer = await handler(context, fields, token).ConfigureAwait(false);
        try { return WireOutput.Reply(request, call.Reply, answer, session.Activity.Sent); }
        finally { (answer as BlobLayout)?.Buffer?.Dispose(); }
      }

      if (length is <= 0 or > WireBlobs.MaximumPieceBytes || !call.Content(fields).IsEmpty ||
          request.Payload.Length > WireBlobs.MaxPayloadBytes - length)
        throw new InvalidDataException("Invalid streamed upload.");
      var slots = call.Name == WireBlobs.AppendPiece ? null : session.BodySlots;
      if (slots != null)
        await slots.WaitAsync(token).ConfigureAwait(false);
      try
      {
        // The container may have stopped taking changes while the request waited.
        store.Core.ThrowUnlessWritable();
        using var buffer = MemoryPool<byte>.Shared.Rent(length);
        var body = buffer.Memory[..length];
        await using (var stream = await session.Peer.OpenStreamAsync(WireBlobs.UploadService, WireBlobs.ReadUploadBody,
            new WireMessage<Guid>(upload, static (w, id) => w.WriteGuid(id)), token).ConfigureAwait(false))
          await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        var reply = await handler(context, call.WithContent(fields, body), token).ConfigureAwait(false);
        return WireOutput.Reply(request, call.Reply, reply, session.Activity.Sent);
      }
      finally { slots?.Release(); }
    });
    operations.Add((call.Service, call.Name), operation);
    if (call.Content != null)
      operations.Add((WireBlobs.UploadService, call.Name), operation);
  }

  void ServeNow<T, R>(WireCall<T, R> call, BlobTarget target, BlobPermissions? required, Func<BlobRequest, T, R> handler)
      => Register(call, target, required, (request, fields, _) => ValueTask.FromResult(handler(request, fields)));

  void ServeStep<T>(WireCall<T, ValueTuple> call, BlobTarget target, BlobPermissions? required, Func<BlobRequest, T, CancellationToken, Task> handler)
      => Register(call, target, required, async (request, fields, token) =>
      {
        await handler(request, fields, token).ConfigureAwait(false);
        return default;
      });

  void ServeStepNow<T>(WireCall<T, ValueTuple> call, BlobTarget target, BlobPermissions? required, Action<BlobRequest, T> handler)
      => ServeNow(call, target, required, (request, fields) =>
      {
        handler(request, fields);
        return default;
      });

  BlobUploadInfo UploadInfo(Guid writeId, BlobUploadRecord upload)
      => new(BlobKeys.UploadId(writeId), upload.Name, upload.TargetOf(writeId), upload.StartedTicks, upload.Options?.Metadata);

  /// <summary>Begins an upload in parts of a blob, or for a null name of a staged blob.</summary>
  async Task<BlobUploadInfo> BeginUploadAsync(BlobRequest request, (string Name, BlobUploadOptions Options, bool Ephemeral) begin,
      CancellationToken cancellationToken)
  {
    var store = request.Store;
    var session = request.Session;
    var (writeId, started) = await store.Uploads.BeginAsync(begin.Name, begin.Options, begin.Ephemeral, cancellationToken).ConfigureAwait(false);
    if (begin.Ephemeral)
    {
      try { session.Hold(store, writeId); }
      catch
      {
        await store.Uploads.DiscardEndedAsync(writeId).ConfigureAwait(false);
        throw;
      }
    }
    return UploadInfo(writeId, new BlobUploadRecord(begin.Name, begin.Options, started, begin.Ephemeral, started));
  }

  async Task<(BlobProperties Properties, long ExpiresTicks)> CompleteUploadAsync(BlobRequest request,
      (string Upload, IReadOnlyList<int> Parts, IReadOnlyDictionary<string, string> Metadata) complete, CancellationToken cancellationToken)
  {
    var store = request.Store;
    var writeId = UploadIdOf(complete.Upload);
    var (record, key) = await store.Uploads.CompleteAsync(writeId, complete.Parts, complete.Metadata, cancellationToken).ConfigureAwait(false);
    request.Session.EndEphemeral(writeId);
    return (record.Properties(store.Name, key), record.Link?.ExpiresTicks ?? 0);
  }

  /// <summary>An upload a client makes of a large blob, which its connection aborts if it closes before the upload ends.</summary>
  static Guid UploadIdOf(string id)
      => BlobKeys.TryParseUpload(id, out var writeId) ? writeId : throw new BlobUploadNotFoundException($"'{id}' is not the id of an upload.");

  /// <summary>The write in pieces a request names, of the kind its operation commits.</summary>
  /// <exception cref="InvalidOperationException">The write is of another kind.</exception>
  static T WriteOf<T>(BlobRequest request, string what) where T : BlobPieceWriter
      => request.Write.Writer as T ?? throw new InvalidOperationException($"The connection's write {request.Write.Id} is not {what}.");

}
