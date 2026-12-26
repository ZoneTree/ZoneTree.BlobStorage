using System.Security.Authentication;
using ZoneTree.BlobStorage.Client;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// A place for the backups of one server: a directory, or a container on another ztblobd. Both have the same contents.
/// Its backups can be listed, checked and restored without the server that made them.
/// </summary>
public sealed class BlobBackupLocation
{
  readonly string directory;
  readonly ZoneTreeBlobClientOptions server;
  readonly string container;

  BlobBackupLocation(string directory, ZoneTreeBlobClientOptions server, string container)
      => (this.directory, this.server, this.container) = (directory, server, container);

  /// <summary>
  /// Backups in a directory, which nothing else uses. Backups create it, readable by the account of the server alone.
  /// Put it on another disk than the data, so that the loss of one leaves the other.
  /// </summary>
  public static BlobBackupLocation InDirectory(string path)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    return new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), null, null);
  }

  /// <summary>Backups in a container of another server, which nothing else uses. Backups create it if the login may.</summary>
  /// <param name="server">The server, and a login that reads and writes the container. Certificates stay the caller's to dispose.</param>
  /// <param name="container">The container.</param>
  public static BlobBackupLocation OnServer(ZoneTreeBlobClientOptions server, string container)
  {
    ArgumentNullException.ThrowIfNull(server);
    BlobNames.ValidateContainer(container);
    return new(null, server, container);
  }

  internal bool IsDirectory => directory != null;

  /// <summary>The directory, or the server and the container.</summary>
  public override string ToString() => directory ?? $"{Describe(server)}/{container}";

  internal static string Describe(ZoneTreeBlobClientOptions server) => server.UnixSocket is { Length: > 0 } socket ? $"unix:{socket}"
      : $"{(server.Host.Contains(':') ? $"[{server.Host}]" : server.Host)}:{server.Port}";

  void RequireDirectory()
  {
    if (!IsDirectory)
      throw new InvalidOperationException($"Only the server that backs up to {this} can change its backups.");
  }

  /// <summary>
  /// Backs up another server into this directory, over a connection that this side opens. It copies only what the
  /// directory does not have yet. One that is interrupted leaves no backup behind, and the next one continues with what
  /// it had copied.
  /// </summary>
  /// <param name="source">The server, and a login that may back it up.</param>
  /// <param name="name">A name that keeps the backup until it is deleted. Without one, it is named after its time and the retention rules apply to it.</param>
  /// <param name="options">The retention rules and the speed limit. The location and the interval stay unset.</param>
  /// <param name="takeOver">Uses the directory although it has the backups of another storage, which can then no longer back up there.</param>
  /// <param name="cancellationToken">Stops the backup.</param>
  /// <exception cref="InvalidOperationException">The name is taken, or the directory is not one that the backups of this server can go to.</exception>
  /// <exception cref="IOException">The server failed or refused, or another process is writing to the directory.</exception>
  public Task<BlobBackup> PullAsync(ZoneTreeBlobClientOptions source, string name = null, BlobBackupOptions options = null, bool takeOver = false,
      CancellationToken cancellationToken = default) => PullAsync(source, name, options, takeOver, null, new(), cancellationToken);

  internal Task<BlobBackup> PullAsync(ZoneTreeBlobClientOptions source, string name, BlobBackupOptions options, bool takeOver, string refusal,
      WorkCounts work, CancellationToken token)
  {
    ArgumentNullException.ThrowIfNull(source);
    RequireDirectory();
    options ??= new();
    options.Validate();
    if (options.Location != null || options.Interval != null)
      throw new ArgumentException("A single backup takes no location or interval.", nameof(options));
    if (name != null)
      BackupNames.ValidateNew(name);
    return BackupPull.RunAsync(new(this, options, new ConsoleLogger(), work), source, this, name, takeOver, refusal, token);
  }

  /// <summary>Deletes a backup in a directory and the space only it uses, without the server it is of.</summary>
  /// <exception cref="InvalidOperationException">There is no such backup, or the location is on a server.</exception>
  /// <exception cref="IOException">Another process is writing to the directory.</exception>
  public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
  {
    BackupNames.ValidatePoint(name);
    return ChangeAsync((writer, target, store) => writer.DeleteAsync(target, store, name, cancellationToken), cancellationToken);
  }

  Task<BlobBackup> ChangeAsync(Func<BackupWriter, IBackupTarget, Guid, Task<BlobBackup>> change, CancellationToken token)
  {
    RequireDirectory();
    var writer = new BackupWriter(this, new(), new ConsoleLogger(), new());
    return UseAsync(create: false, async target =>
        await change(writer, target, await writer.ReadStoreAsync(target, token).ConfigureAwait(false)).ConfigureAwait(false), token);
  }

  /// <summary>Lists the backups, newest first.</summary>
  /// <exception cref="DirectoryNotFoundException">There is no such directory or container.</exception>
  public Task<IReadOnlyList<BlobBackup>> ListAsync(CancellationToken cancellationToken = default)
      => UseAsync(create: false, target => BackupReader.ListAsync(target, cancellationToken), cancellationToken);

  /// <summary>Reads everything a backup needs and checks it.</summary>
  /// <param name="name">The backup, or null for the newest one.</param>
  /// <param name="removeDamaged">
  /// Deletes what turns out damaged in a directory, so the next backup copies it again if its server still has it. Every
  /// backup that needs it stays incomplete until then.
  /// </param>
  /// <param name="cancellationToken">Stops the check.</param>
  /// <exception cref="InvalidDataException">Something is missing or damaged. The message names it.</exception>
  /// <exception cref="InvalidOperationException">There is no such backup.</exception>
  public Task<BlobBackup> VerifyAsync(string name = null, bool removeDamaged = false, CancellationToken cancellationToken = default)
      => removeDamaged ? ChangeAsync((writer, target, store) => writer.RepairAsync(target, store, name, cancellationToken), cancellationToken)
          : UseAsync(create: false, target => BackupReader.VerifyAsync(target, name, removeDamaged: false, cancellationToken), cancellationToken);

  /// <summary>Restores a backup to a new data directory, which appears once it is complete.</summary>
  /// <param name="name">The backup, or null for the newest one.</param>
  /// <param name="dataDirectory">The directory to create.</param>
  /// <param name="storage">The metadata and volume settings of the restored storage.</param>
  /// <param name="cancellationToken">Stops the restore, which then leaves nothing behind.</param>
  /// <remarks>
  /// Backups have no logins. Call <see cref="ZoneTreeBlobServer.InitializeAsync(string, ZoneTreeBlobUser, CancellationToken)"/>
  /// afterwards, or supply users. The restored storage is another one to the location, so its own backups have to take
  /// the location over or go to a new one.
  /// </remarks>
  /// <exception cref="InvalidDataException">Something is missing or damaged. The message names it.</exception>
  /// <exception cref="InvalidOperationException">There is no such backup.</exception>
  /// <exception cref="IOException">The data directory exists.</exception>
  public Task<BlobBackup> RestoreAsync(string name, string dataDirectory, BlobStorageOptions storage = null, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
    return UseAsync(create: false, target => BackupReader.RestoreAsync(target, name, dataDirectory, storage ?? new(), cancellationToken), cancellationToken);
  }

  /// <summary>Opens the location, for a caller that works on it.</summary>
  /// <param name="create">Whether the caller writes backups, so that a missing location is created.</param>
  /// <param name="use">The work.</param>
  /// <param name="token">Stops waiting for a server.</param>
  internal async Task<T> UseAsync<T>(bool create, Func<IBackupTarget, Task<T>> use, CancellationToken token)
  {
    if (!OperatingSystem.IsLinux())
      throw new PlatformNotSupportedException("Blob storage requires Linux.");
    try
    {
      if (directory != null && !create && !Directory.Exists(directory))
        throw Missing(null);
      IBackupTarget target = directory != null ? new DirectoryTarget(directory)
          : await ServerTarget.ConnectAsync(server, container, create, token).ConfigureAwait(false);
      await using (target.ConfigureAwait(false))
        return await use(target).ConfigureAwait(false);
    }
    // To whoever asked this server for a backup, these would read as errors of the request instead of the location.
    catch (Exception error) when (!token.IsCancellationRequested && error is UnauthorizedAccessException or OperationCanceledException or
        AuthenticationException or BlobQuotaExceededException or BlobConditionFailedException)
    {
      throw new IOException($"The backup location {this} failed. {error.Message}", error);
    }
    catch (BlobContainerNotFoundException error)
    {
      throw Missing(error);
    }
  }

  DirectoryNotFoundException Missing(Exception error) => new($"There is no backup location {this}.", error);
}
