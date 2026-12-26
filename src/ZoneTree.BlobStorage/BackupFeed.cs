namespace ZoneTree.BlobStorage;

/// <summary>What a backup has from the one before: the change counts of the containers whose records it took, in one run of their server.</summary>
internal sealed record KnownRecords(Guid Run, IReadOnlyDictionary<long, long> Changes);

/// <summary>A container of a snapshot, without those left out of backups. Of a known one, no record changed.</summary>
internal readonly record struct SnapshotContainer(long Id, long Changes, long Blobs, bool IsKnown);

/// <summary>A server at one moment, which it holds until the snapshot ends.</summary>
/// <param name="Id">Names the snapshot in the calls that read it.</param>
/// <param name="Run">The run of the server, whose change counts mean nothing to another.</param>
/// <param name="Containers">All containers, including those left out.</param>
/// <param name="Catalog">The settings of all containers.</param>
/// <param name="Contents">The containers it has.</param>
internal sealed record SnapshotInfo(Guid Id, Guid Run, int Containers, byte[] Catalog, SnapshotContainer[] Contents);

/// <summary>A volume of a snapshot, up to the last byte it needs, and what tells it from another with its number.</summary>
internal readonly record struct SnapshotVolume(long Container, long Number, ulong Identity, long Length);

/// <summary>The calls with which one server backs up another, as a client makes them.</summary>
internal interface IBackupFeed
{
  /// <summary>Reads the ID of the storage.</summary>
  Task<Guid> ReadStoreAsync(CancellationToken cancellationToken);

  Task<SnapshotInfo> BeginAsync(KnownRecords known, CancellationToken cancellationToken);

  /// <summary>Opens the chunks of the records, in which those that the caller has come without their content.</summary>
  /// <param name="snapshot">The snapshot.</param>
  /// <param name="stored">The hashes of the chunks the caller has, one after the other.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  Task<Stream> OpenRecordsAsync(Guid snapshot, ReadOnlyMemory<byte> stored, CancellationToken cancellationToken);

  Task<IReadOnlyList<SnapshotVolume>> ReadVolumesAsync(Guid snapshot, CancellationToken cancellationToken);

  /// <summary>Opens a range of a volume, which ends with its checksum.</summary>
  Task<Stream> OpenPieceAsync(Guid snapshot, SnapshotVolume volume, long start, long end, CancellationToken cancellationToken);

  /// <summary>Lets the snapshot go. A connection that closes does too.</summary>
  Task EndAsync(Guid snapshot, bool completed, CancellationToken cancellationToken);
}
