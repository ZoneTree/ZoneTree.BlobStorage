namespace ZoneTree.BlobStorage.Server;

/// <summary>The storage that a backup is of: this server's, or one that a client reads.</summary>
internal interface IBackupOrigin
{
  /// <summary>The ID of the storage, which its backups know it by.</summary>
  Guid Store { get; }

  /// <summary>Holds the storage as it is at this moment. Clients go on with their work.</summary>
  Task<IBackupSnapshot> FreezeAsync(KnownRecords known, CancellationToken token);
}

/// <summary>A storage at one moment. Its records are read first and once, as the snapshot of the metadata goes with them.</summary>
internal interface IBackupSnapshot : IAsyncDisposable
{
  SnapshotInfo Info { get; }

  /// <summary>Cuts the records of the containers that are not known into chunks, in the order of the containers.</summary>
  /// <param name="upload">What the location has.</param>
  /// <param name="token">Ends the reading.</param>
  IAsyncEnumerable<RecordStep> ReadRecordsAsync(BackupUpload upload, CancellationToken token);

  /// <summary>Lists the volumes once no write can change the bytes that the snapshot needs.</summary>
  Task<IReadOnlyList<SnapshotVolume>> ReadVolumesAsync(CancellationToken token);

  /// <summary>Opens a piece of a volume as a location stores it, with its checksum.</summary>
  Task<Stream> OpenPieceAsync(SnapshotVolume volume, VolumePiece piece, CancellationToken token);

  /// <summary>Notes that the backup is complete.</summary>
  Task CompleteAsync(BlobBackup backup);
}

/// <summary>A step through the records: a chunk, or the end of a container, which has no hash.</summary>
/// <param name="Container">The container.</param>
/// <param name="Hash">The hash of the chunk's rows.</param>
/// <param name="Rows">The rows of a chunk that the location lacks, unless it comes with its content.</param>
/// <param name="Content">The chunk as a location stores it.</param>
/// <param name="Bytes">At the end of a container, the bytes of its rows.</param>
internal readonly record struct RecordStep(long Container, byte[] Hash, byte[] Rows = null, byte[] Content = null, long Bytes = 0);
