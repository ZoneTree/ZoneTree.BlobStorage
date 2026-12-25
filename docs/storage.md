# Storage, hosting and recovery

[Overview](../README.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md)

## Data layout

Each root belongs to one daemon process. All containers share one raw ZoneTree,
one maintainer and one ordered write-ahead log (WAL). The file names below
are relative to the data root.

| Path | Contents |
| --- | --- |
| `ztblobd.json` | Listener, connection and storage settings |
| `storage/metadata/` | Private ZoneTree directory (0700) containing the container catalog, daemon logins, blob metadata, history, uploads and small inline payloads |
| `storage/blobs/<id>/` | Volume files containing larger payloads in checksummed extents |
| `storage/backups/<name>/` | Completed backup manifest, record snapshots and volume data |

Keep the entire root on persistent local storage. Do not copy individual
live files as a backup. Startup takes an exclusive lock, validates the catalog,
replays unfinished multi-record operations, rebuilds usage counts, and
discards temporary uploads left by closed connections. Explicit multipart
uploads can resume by ID. Checksums detect corruption while reading data.
Recovery from lost or damaged data requires a separate backup.

### Key layout and recovery

The first element of each composite key identifies its scope. Zero is reserved
for the container ID sequence, catalog entries and daemon accounts. Each
container has a positive ID. Its blobs, older versions, parts, uploads, stages,
volumes and recovery intents all start with that ID. A container scan stops at
its prefix boundary, even when another container has identical blob names.

`WriteAheadLogMode.Shared` keeps journal entries ordered across memory
segments. The server flushes new extents before publishing references to them
and syncs the WAL before acknowledging durable writes. A multi-key change
records an intent first. Recovery finishes any remaining intents before
rebuilding usage and quota counts.

Deleting a container records its removal and retires its ID. Once outstanding
requests drain, background cleanup reclaims its volumes and keys. Startup
retries unfinished cleanup. Recreating the same name assigns a new ID.

This layout requires a fresh root. Earlier development data directories and
backups use an incompatible format. There is no automatic conversion.

## Storage settings

The [daemon configuration](ztblobd.md#configuration) shows the default values.
The embedded server uses [BlobStorageOptions](../src/ZoneTree.BlobStorage.Server/BlobStorageOptions.cs).

| Setting | Default | Behavior |
| --- | --- | --- |
| `VolumeSize` | 1 GiB | Target per volume, minimum 8 MiB. Sealed volumes are eligible for compaction. |
| `InlineSize` | 4 KiB | Store small blobs with metadata. Set to 0 for volumes or up to 64 KiB. |
| `CompactionThreshold` | 0.5 | Consider a sealed volume once this fraction is unused. Range 0.05 through 1. |
| `CompactionInterval` | 1 minute | Delay between compaction and orphan-part cleanup rounds. |
| `DownloadLease` | 1 minute | Renewable protection for an active reader's volumes and parts. Minimum 1 second. |
| `StageLifetime` | 1 day | Time from staging to eligibility for expiry. Minimum 1 second. |
| `StageSweepInterval` | 1 hour | Delay between expired stage scans. |

Allow free space for compaction and backups. The container's logical quota
counts current and staged bytes, retained versions and pending upload parts.
Versions do not count toward the blob count. Reclaimed space can lag logical
deletes while a reader has a lease or the volume is still open. Inspect
`GetStatisticsAsync()` and the administrator's `GetServerStatisticsAsync()`
to compare logical usage and stored volume bytes.

## Online backup

Run the following against a running server. For a system service, run the
command as an account that can read the configuration and access its socket.
The administrator password is requested separately.

```sh
ztblobd backup --data "$HOME/ztblob" --admin admin --name daily
```

Use a new name starting with a letter or digit. The command prints the
completed directory. You can also call `await client.BackupAsync("daily")`.
A backup freezes one ZoneTree snapshot for the catalog and all included
containers while clients continue working. The export writes checksummed
records from the selected container prefixes and pins their volumes during
the copy. Accounts and SCRAM credentials stay out of the backup. Containers
created with `ExcludedFromBackups = true` retain their configuration and grants
and restore empty. Keep a separate account recovery plan.
Copy the **whole completed backup directory** to independent storage.
Local backups share the failure domain of the original data.

## Restore

Choose a fresh root and an unused listener. Restore rejects existing server
data. It replays pending record changes and checks referenced volume lengths
before moving the restored storage into place.

```sh
ztblobd restore --from "$HOME/ztblob/storage/backups/daily" \
  --data "$HOME/ztblob-restored" --admin admin --port 7801
ztblobd run --data "$HOME/ztblob-restored"
```

Restore initializes a new administrator. Reconfigure TLS, recreate required
logins and verify container grants before exposing the new endpoint.
Permissions refer to principal names, so reusing a name can grant access
to its previous containers. Verify representative downloads, versions and
counts before switching clients. Keep the original root until verification
finishes.

## Embed the server

Reference `ZoneTree.BlobStorage.Server` and `ZoneTree.BlobStorage.Client`.
This example opens an engine directory directly. Its caller owns user
management, certificate lifetime and graceful shutdown. Accounts supplied via
`ZoneTreeBlobServerOptions.Users` are used in memory for that server lifetime.
The application supplies them again on the next start.

```csharp
using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server;

var password = Environment.GetEnvironmentVariable("ZTBLOB_PASSWORD")
    ?? throw new InvalidOperationException("Set ZTBLOB_PASSWORD.");
await using var server = await ZoneTreeBlobServer.StartAsync(new()
{
    DataDirectory = "./embedded-storage",
    EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)],
    Users = [ZoneTreeBlobUser.Create("admin", password, isAdmin: true)]
});
await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
{
    Port = ((IPEndPoint)server.LocalEndPoints[0]).Port,
    UserName = "admin",
    Password = password
});
var files = await client.GetOrCreateContainerAsync("files");
Console.WriteLine(files.Name);
```

Store verifier material securely and load it with
`ZoneTreeBlobUser.FromCredential` when managing accounts externally.
`ZoneTreeBlobServer.RestoreAsync(backup, newDataDirectory)` restores the
engine into an unused directory. Start the server on that directory after
restore completes.
