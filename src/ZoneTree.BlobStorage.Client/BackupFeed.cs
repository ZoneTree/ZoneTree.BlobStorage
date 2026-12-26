using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BackupFeed(ZoneTreeBlobClient client) : IBackupFeed
{
  public Task<Guid> ReadStoreAsync(CancellationToken cancellationToken) => client.CallAsync(WireBackups.Store, WireTarget.None, default, cancellationToken);

  public Task<SnapshotInfo> BeginAsync(KnownRecords known, CancellationToken cancellationToken)
      => client.CallAsync(WireBackups.Begin, WireTarget.None, known, cancellationToken);

  public Task<Stream> OpenRecordsAsync(Guid snapshot, ReadOnlyMemory<byte> stored, CancellationToken cancellationToken)
      => OpenAsync(WireBackups.ReadRecords, (snapshot, stored), static (writer, request) =>
      {
        writer.WriteGuid(request.snapshot);
        writer.WriteBytes(request.stored.Span);
      }, cancellationToken);

  public Task<IReadOnlyList<SnapshotVolume>> ReadVolumesAsync(Guid snapshot, CancellationToken cancellationToken)
      => client.CallAsync(WireBackups.Volumes, WireTarget.None, snapshot, cancellationToken);

  public Task<Stream> OpenPieceAsync(Guid snapshot, SnapshotVolume volume, long start, long end, CancellationToken cancellationToken)
      => OpenAsync(WireBackups.ReadPiece, (snapshot, volume, start, end), static (writer, request) =>
      {
        writer.WriteGuid(request.snapshot);
        WireBackups.Write(writer, request.volume);
        writer.WriteLong(request.start);
        writer.WriteLong(request.end);
      }, cancellationToken);

  public Task EndAsync(Guid snapshot, bool completed, CancellationToken cancellationToken)
      => client.CallAsync(WireBackups.End, WireTarget.None, (snapshot, completed), cancellationToken);

  async Task<Stream> OpenAsync<T>(string operation, T request, Action<FormatWriter, T> write, CancellationToken cancellationToken)
      => await client.Peer.OpenStreamAsync(WireBlobs.Service, operation, new WireMessage<T>(request, write), cancellationToken).ConfigureAwait(false);
}
