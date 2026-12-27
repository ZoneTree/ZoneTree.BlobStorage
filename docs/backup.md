# Backup and restore

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md) · [Storage and recovery](storage.md) · [Metrics](metrics.md)

A running server backs up all its containers to a directory or to a container
on another `ztblobd`, on request or on a schedule. Another machine can also
[pull](#pull-backups-to-your-own-machine) backups from it. Each backup copies
only what the location does not have yet, and each restores on its own. Clients
continue to read and write meanwhile.

| Location | Protects against |
| --- | --- |
| Directory on another disk or a mounted share | Loss of the data disk, deleted blobs |
| Another `ztblobd` on another machine | Loss of the machine too |
| Directory on a machine that pulls, such as your PC | Loss of the machine too. The server needs no way to reach yours. |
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

On the **server with the data**, store the password in a
[password file](ztblobd.md#password-files). Then name that server, the login
and a container.

```sh
ztblobd protect-password ./data/backup-password
```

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
not encrypted at either location, so protect them like the data. Blobs that your
application [encrypts itself](encryption.md) stay encrypted in them.

## Pull backups to your own machine

Your machine connects to the server and copies the backup into a local
directory. It can be behind a router, asleep most of the day, and needs only
the `ztblobd` command, with no server of its own running.

On the **server**, create a login that can only take backups:

```sh
ztblobd user create backup --data ./data --back-up
```

On **your machine**, pull:

```sh
ztblobd backup pull --server media.example.com --user backup --directory ~/backups/media
```

The command asks for the password of the login. The first pull copies
everything, and later ones only what changed. The directory has the same
contents as one that a server backs up to, so the other commands work on it:

```sh
ztblobd backup list --from ~/backups/media
ztblobd backup verify --from ~/backups/media
ztblobd restore --from ~/backups/media --data ./restored --admin admin
```

### Pull on a schedule

If a `ztblobd` runs on your machine anyway, store the password in a
[password file](ztblobd.md#password-files), here in its data root:

```sh
ztblobd protect-password ./data/media-password
```

Then add the server to its `ztblobd.json` and restart it:

```json
{
  "Pull": [
    {
      "Server": "media.example.com",
      "User": "backup",
      "PasswordFile": "media-password",
      "Directory": "/home/you/backups/media",
      "Interval": "1.00:00:00",
      "KeepDaily": 14
    }
  ]
}
```

A pull that was due while your machine was off or asleep runs once it is back.
Relative paths start at the data root. Add one entry with its own directory for each server.

An installed system service can write to its data root only. Use a relative
`Directory` there, allow another one
[as above](#back-up-to-a-directory), or install a
[per-user service](ztblobd.md#install-a-system-service) with `--user-service`,
which can write to your home directory.

A [Windows service](ztblobd.md#other-directories) can write to any directory that
you give its account access to.

Without a server on your machine, let cron, a systemd timer or the Windows Task
Scheduler run the command:

```sh
ztblobd protect-password ~/.config/media-password
ztblobd backup pull --server media.example.com --user backup --directory ~/backups/media \
  --password-file ~/.config/media-password --keep-daily 14
```

Run the first pull in a terminal. Without one, the command does not start in an
empty directory, since a disk that is not mounted looks the same. `--take-over`
overrides this.

### Options

| `Pull` | Flag for `backup pull` | Meaning |
| --- | --- | --- |
| `Server`, `User`, `Directory` | `--server`, `--user`, `--directory` | Required. The server is `host:port`, `[IPv6]:port` or `unix:/path`. The port defaults to 7800. |
| `PasswordFile` | `--password-file` | Password of the login. The command also takes it from `ZTBLOBD_PULL_PASSWORD` or asks. |
| `Interval` | — | Required for `Pull`. Time from the start of a pull to the start of the next. |
| `KeepLast`, `KeepDaily`, `KeepWeekly` | `--keep-last`, `--keep-daily`, `--keep-weekly` | Retention, as [below](#settings). |
| `MaximumBytesPerSecond` | `--maximum-bytes-per-second` | Average speed limit. |
| `TlsRootCertificate`, `TlsClientCertificate`, `TlsClientKey`, `AllowUnencryptedTcp` | `--tls-root-certificate`, `--tls-client-certificate`, `--tls-client-key`, `--allow-unencrypted-tcp` | The connection, as for [another ztblobd](#back-up-to-another-ztblobd). |
| — | `--name` | Name a backup, which then stays until you delete it. |
| — | `--take-over` | Use a directory of [another storage](#one-storage-per-location), or start anew without a terminal. |

### Connection and access

- The server must listen on an address your machine can reach, with
  [TLS](ztblobd.md#tls). Inside a VPN such as WireGuard, both sides can allow
  unencrypted TCP instead.
- If the server listens on loopback only, use an SSH tunnel:
  `ssh -N -L 17800:127.0.0.1:7800 you@media.example.com`, then
  `--server 127.0.0.1:17800`.
- The login reads all blobs of the server through its backups, so protect its
  password like the data. It cannot write, delete, list containers or manage
  anything. The server cannot reach the backups on your machine.
- If the connection breaks, no backup is left behind and the next pull
  continues with what was copied. The server frees the volumes it kept for the
  pull at once, or within about a minute if your machine went to sleep.
- The command makes the server read all its metadata each time, though it
  sends only what is new. A pull on a schedule skips containers that did not
  change, as long as both sides keep running.
- A pull can go to a directory only, not to a container.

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

With `--from`, `list`, `verify` and `delete` work on a directory without its
server:

```sh
ztblobd backup delete --from ~/backups/media --name before-upgrade
ztblobd backup verify --from ~/backups/media --remove-damaged
```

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

It pulls backups of another server too, once or on the schedule of a server:

```csharp
ZoneTreeBlobClientOptions media = new() { Host = "media.example.com", UserName = "backup", Password = password };
var pulled = BlobBackupLocation.InDirectory("/home/you/backups/media");
await pulled.PullAsync(media, options: new() { KeepDaily = 14 });

await using var home = await ZoneTreeBlobServer.StartAsync(new()
{
    DataDirectory = "./home/storage",
    Pulls = [new(media, new() { Location = pulled, Interval = TimeSpan.FromDays(1), KeepDaily = 14 })]
});
```

## Monitor backups

Alert on `ztblob_backup_last_success_timestamp_seconds`, which also shows that
backups have stopped running. The log of the daemon has a line for each
completed or failed backup. For pulled backups, alert on
`ztblob_backup_last_pulled_timestamp_seconds` of the server, or on
`ztblob_pull_last_success_timestamp_seconds` of the `ztblobd` that pulls. See the [metrics](metrics.md#metadata-maintenance-and-backups)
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
