# Backup and restore

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md) · [Storage and recovery](storage.md) · [Metrics](metrics.md)

A running server backs up all its containers to a directory or to a container
on another `ztblobd`, on request or on a schedule. Each backup sends only what
the location does not have yet, and each restores on its own. Clients continue
to read and write meanwhile.

| Location | Protects against |
| --- | --- |
| Directory on another disk or a mounted share | Loss of the data disk, deleted blobs |
| Another `ztblobd` on another machine | Loss of the machine too |
| `storage/backups` in the data root, the default | Deleted blobs only. It shares the disk with the data. |

## Back up to a directory

Add a `Backup` section to `ztblobd.json` and restart the server.

```json
{
  "Backup": {
    "Directory": "/mnt/backup/media",
    "Interval": "01:00:00",
    "KeepLast": 24,
    "KeepDaily": 7,
    "KeepWeekly": 8
  }
}
```

This backs up every hour and keeps the last 24 backups, the newest of each of
7 days and the newest of each of 8 weeks. The directory must be empty or not
exist yet. Use a separate one for each server. Files in it are readable
by the account of the server only.

An [installed service](ztblobd.md#install-a-system-service) can write to its
data root only. Create the directory and allow it for the unit:

```sh
sudo install -d -o ztblobd -g ztblobd -m 0700 /mnt/backup/media
sudo systemctl edit ztblobd-media.service
```

```ini
[Service]
ReadWritePaths=-/mnt/backup/media
```

```sh
sudo "$(command -v ztblobd)" restart --name media
```

With the `-`, the server also starts while the disk is not mounted. Backups
then fail until you mount it and restart the service.

## Back up to another ztblobd

On the **backup server**, create a login that may create containers.

```sh
ztblobd user create media-backup --data ./vault --create-containers
```

On the **server with the data**, name that server, the login and a container.
Put the password on one line of a file that only the service account can read.

```json
{
  "Backup": {
    "Server": "backup.example.com:7800",
    "Container": "media",
    "User": "media-backup",
    "PasswordFile": "backup-password",
    "Interval": "01:00:00",
    "KeepLast": 24,
    "KeepDaily": 7
  }
}
```

The first backup creates the container. Use a separate container for each
server and nothing else in it. You can create the container yourself instead.
The login then needs only `Read` and `Write` on it. Leave versioning off,
since old versions would keep the space of deleted backups.

The connection uses TLS. For a certificate from your own authority, set
`TlsRootCertificate`. A backup server that asks for client certificates needs
`TlsClientCertificate` and, for a key in another file, `TlsClientKey`.
Inside a VPN such as WireGuard you can set `AllowUnencryptedTcp` to `true`
here and on the backup server.

The container is left out of the backup server's own backups. The backups are
not encrypted at either location, so protect it like the data.

## Settings

| `Backup` | Flag for `run`, `init` and `restore` | Meaning |
| --- | --- | --- |
| `Directory` | `--backup-directory` | Back up to this directory. Relative paths start at the data root. |
| `Server` | `--backup-server` | Back up to this server: `host:port`, `[IPv6]:port` or `unix:/path`. The port defaults to 7800. |
| `Container`, `User` | `--backup-container`, `--backup-user` | Container and login on that server. |
| `PasswordFile` | `--backup-password-file` | Password of the login, unless `ZTBLOBD_BACKUP_PASSWORD` has it. |
| `TlsRootCertificate`, `TlsClientCertificate`, `TlsClientKey` | `--backup-tls-root-certificate`, `--backup-tls-client-certificate`, `--backup-tls-client-key` | PEM files for the connection. |
| `AllowUnencryptedTcp` | `--backup-allow-unencrypted-tcp` | Connect without TLS. |
| `Interval` | `--backup-interval` | Time from the start of a backup to the start of the next. Without it, backups run on request only. |
| `KeepLast`, `KeepDaily`, `KeepWeekly` | `--backup-keep-last`, `--backup-keep-daily`, `--backup-keep-weekly` | Retention. A backup stays while any rule keeps it. Without a rule, all stay. |
| `MaximumBytesPerSecond` | `--backup-maximum-bytes-per-second` | Average speed limit, such as `"20MiB"`. At least 64 KiB. |

Environment variables follow the [usual names](ztblobd.md#configuration), such
as `ZTBLOBD_BACKUP_INTERVAL`.

- Days and ISO weeks are in UTC. Those without a backup do not count.
- A backup that was due while the server was down runs once it starts.
- After a failure the server logs the cause and tries again after one minute,
  then at growing intervals of up to an hour.
- A backup that is cut off leaves no backup behind. The next one continues
  with what it had sent.

## Create, list, verify and delete

These commands use an administrator login on the running server.

```sh
ztblobd backup --data ./data
ztblobd backup --data ./data --name before-upgrade
ztblobd backup list --data ./data
ztblobd backup verify --data ./data
ztblobd backup delete --data ./data --name before-upgrade
```

A backup with a name of its own stays until you delete it. Others are named
after their time, such as `20260314T010000.000Z`, and follow the retention
rules. `list` shows the bytes each backup restores and those it had to send.

`verify` reads all that a backup needs and checks it, by default for the newest
one. With `--remove-damaged` it also deletes what is damaged. The next backup
then sends it again, as far as the server still has it, which also repairs the
earlier backups that share it.

## Restore

A restore needs only the backups. The server that made them can be gone.
It creates a new data root and by default takes the newest backup.

```sh
ztblobd backup list --from /mnt/backup/media
ztblobd restore --from /mnt/backup/media --data ./restored --admin admin
ztblobd run --data ./restored
```

From another server, use a login that can read the container.
The command asks for its password, or reads it from `ZTBLOBD_FROM_PASSWORD` or
`--from-password-file`.

```sh
ztblobd restore --data ./restored --admin admin --name before-upgrade \
  --from-server backup.example.com:7800 --from-container media --from-user media-backup
```

`--from-tls-root-certificate`, `--from-tls-client-certificate`,
`--from-tls-client-key` and `--from-allow-unencrypted-tcp` correspond to the
settings above. `backup list` and `backup verify` accept the same options.

The restore checks everything it reads, and the new root appears only once it
is complete. Then:

1. Recreate the logins. Backups have none, and the restore creates only the
   administrator. Permissions refer to names, so a new login with
   an old name gets the access that name had.
2. Set up the listeners and TLS again. Backups do not include `ztblobd.json`.
3. Configure backups. The restored storage is a new one to the location, so
   give it a new location, or [take the old one over](#one-storage-per-location).
4. Check a few downloads before you switch clients or delete the original.

Try a restore from time to time, and before you need it.

## One storage per location

Two servers that shared a location would delete each other's data. A location
therefore belongs to the storage that first used it, and the server refuses:

- a location that belongs to another storage, for example the one this
  storage was restored from,
- a directory or container with other contents,
- a location whose backups are gone. Usually the disk is not mounted.

To use the first or the last anyway, take the location over once. A storage
that used it before can then no longer back up there. The backups it made stay,
and the retention rules apply to them too.

```sh
ztblobd backup --take-over --data ./data
```

## From an application

Administrators can manage backups through the [client](client.md), and an
[embedded server](storage.md#embed-the-server) has the same `Backups` property.

```csharp
var backup = await client.Backups.CreateAsync();
Console.WriteLine($"{backup.Name}: sent {backup.SentBytes} of {backup.Size} bytes");

foreach (var item in await client.Backups.ListAsync())
    Console.WriteLine($"{item.Name} {item.CreatedAt:u}");
await client.Backups.VerifyAsync();
```

Configure an embedded server through its options:

```csharp
var location = BlobBackupLocation.OnServer(new()
{
    Host = "backup.example.com",
    UserName = "media-backup",
    Password = password
}, container: "media");

await using var server = await ZoneTreeBlobServer.StartAsync(new()
{
    DataDirectory = "./data/storage",
    Backup = new()
    {
        Location = location,  // or BlobBackupLocation.InDirectory("/mnt/backup/media")
        Interval = TimeSpan.FromHours(1),
        KeepLast = 24,
        KeepDaily = 7
    }
});
```

`BlobBackupLocation` also lists, verifies and restores without a server.
`InitializeAsync` creates the first administrator of the restored storage.

```csharp
await location.RestoreAsync(name: null, "./restored/storage");
await ZoneTreeBlobServer.InitializeAsync("./restored/storage",
    ZoneTreeBlobUser.Create("admin", adminPassword, isAdmin: true));
```

## Monitor backups

Alert on `ztblob_backup_last_success_timestamp_seconds`, which also shows that
backups have stopped running. The log of the daemon has a line for each
completed or failed backup. See the [metrics](metrics.md#metadata-maintenance-and-backups)
and the [suggested alerts](metrics.md#suggested-alerts).

## What to expect

- Backups are not replication. After a loss you go back to the last backup, so
  you lose up to one interval of writes, plus the time the last backup took.
- A backup shows all containers at one moment. Writes after its start are not
  part of it.
- The first backup sends everything. Later ones send new blobs and the changed
  parts of the metadata. [Compaction](storage.md#storage-maintenance) moves
  blobs to new volumes, and the next backup sends those again.
- While a backup runs, the server keeps the volumes it reads. Space from
  deletes and compaction in them becomes free after it ends.
- The space of deleted backups becomes free once no other backup needs it. With
  a very large history this happens once a day.
- Containers created with `ExcludedFromBackups` keep their settings and
  permissions and are empty after a restore.
- Containers that startup could not open are left out, with a warning in the log.
- Do not edit the location or copy it during a backup. A copy made while no
  backup runs is a complete location.

The location holds the metadata as compressed chunks named after their
SHA-256 hash, the volumes in pieces of up to 64 MiB with a checksum each, and
one description for each backup. A directory and a container have the same contents.
