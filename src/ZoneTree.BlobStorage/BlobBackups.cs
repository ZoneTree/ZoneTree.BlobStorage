namespace ZoneTree.BlobStorage;

/// <summary>A completed backup: every container that is not excluded, as it was at one moment.</summary>
/// <param name="Name">The name a restore takes. Backups created without a name are named after their time.</param>
/// <param name="CreatedAt">The moment the backup shows.</param>
/// <param name="Containers">Containers, including the excluded ones, of which it only has the settings.</param>
/// <param name="Blobs">Blobs in the containers.</param>
/// <param name="Size">Bytes of metadata and volumes that a restore brings back.</param>
/// <param name="SentBytes">Bytes this backup added to its location. Earlier backups had sent the rest.</param>
/// <param name="IsDamaged">Its description cannot be read, so it cannot be restored. Only the name and the time are known.</param>
public sealed record BlobBackup(string Name, DateTimeOffset CreatedAt, int Containers, long Blobs, long Size, long SentBytes,
    bool IsDamaged = false);

internal enum BackupAction : byte { Create, Verify, Delete }

internal readonly record struct BackupRequest(BackupAction Action, string Name, bool Option = false);

/// <summary>Creates and manages the backups of a server at the location it is configured with. Remote calls require an administrator.</summary>
public sealed class BlobBackups
{
  readonly Func<CancellationToken, Task<IReadOnlyList<BlobBackup>>> list;
  readonly Func<BackupRequest, CancellationToken, Task<BlobBackup>> execute;

  internal BlobBackups(Func<CancellationToken, Task<IReadOnlyList<BlobBackup>>> list,
      Func<BackupRequest, CancellationToken, Task<BlobBackup>> execute)
  {
    this.list = list;
    this.execute = execute;
  }

  /// <summary>Reads a backup from the server of a client; null for a server in this process.</summary>
  internal IBackupFeed Feed { get; init; }

  /// <summary>
  /// Backs up now, sending only what the location does not have yet. An interrupted backup leaves no backup behind, and
  /// the next one continues with what it had sent.
  /// </summary>
  /// <param name="name">
  /// A name of ASCII letters, digits, '-', '_' and '.', which keeps the backup until it is deleted. Without a name, the
  /// backup is named after its time and the server's retention rules apply to it.
  /// </param>
  /// <param name="takeOver">
  /// Uses the location although it belongs to another storage, or although the backups this server made there are gone.
  /// The other storage can no longer back up there.
  /// </param>
  /// <param name="cancellationToken">Stops the backup.</param>
  /// <exception cref="InvalidOperationException">The name is taken, or the location is not one this storage can use.</exception>
  public Task<BlobBackup> CreateAsync(string name = null, bool takeOver = false, CancellationToken cancellationToken = default)
      => execute(new(BackupAction.Create, name, takeOver), cancellationToken);

  /// <summary>Lists the backups at the location, newest first.</summary>
  public Task<IReadOnlyList<BlobBackup>> ListAsync(CancellationToken cancellationToken = default) => list(cancellationToken);

  /// <summary>Reads everything a backup needs and checks it.</summary>
  /// <param name="name">The backup, or null for the newest one.</param>
  /// <param name="removeDamaged">
  /// Deletes what turns out damaged, so the next backup sends it again if the server still has it. Every backup that
  /// needs it stays incomplete until then.
  /// </param>
  /// <param name="cancellationToken">Stops the check.</param>
  /// <exception cref="InvalidDataException">Something is missing or damaged. The message names it.</exception>
  public Task<BlobBackup> VerifyAsync(string name = null, bool removeDamaged = false, CancellationToken cancellationToken = default)
      => execute(new(BackupAction.Verify, name, removeDamaged), cancellationToken);

  /// <summary>Deletes a backup and the space only it uses.</summary>
  /// <exception cref="InvalidOperationException">There is no such backup.</exception>
  public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    return execute(new(BackupAction.Delete, name), cancellationToken);
  }
}
