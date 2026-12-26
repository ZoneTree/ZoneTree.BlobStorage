# Storage, hosting and recovery

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md) · [Metrics](metrics.md)

## Data layout

One daemon or embedded server owns the storage directory at a time.
All containers share one raw ZoneTree, one maintainer and one ordered
write-ahead log (WAL). The file names below are relative to the daemon root.

| Path | Contents |
| --- | --- |
| `ztblobd.json` | Listener, connection and storage settings |
| `storage/metadata/` | Private ZoneTree directory (0700) containing the container catalog, persisted logins, blob metadata, history, uploads and small inline payloads |
| `storage/blobs/<id>/` | Volume files containing larger payloads in checksummed extents |
| `storage/backups/<name>/` | Completed backup manifest, record snapshots and volume data |

Keep the entire root on persistent local storage. Do not copy individual
live files as a backup. Startup takes an exclusive lock, reads the catalog,
replays unfinished multi-record operations, loads usage counts, restores
pending extents and discards temporary uploads left by closed connections.
A clean shutdown saves the usage counts. After a crash, startup rebuilds
them by reading every record, so it takes longer the more blobs there are.
Explicit multipart uploads can resume by ID. Checksums detect corruption
while reading data.
Recovery from lost or damaged data requires a separate backup.
A [damaged record](#damaged-records) does not stop the server from starting.

### Key layout and recovery

The first element of each composite key identifies its scope. Zero is reserved
for the container ID sequence, catalog entries and persisted accounts. Each
container has a positive ID. Its blobs, older versions, parts, uploads, stages,
volumes, temporary extent copies and recovery intents all start with that ID.
A container scan stops at its prefix boundary, even when another container
has identical blob names.

`WriteAheadLogMode.Shared` keeps journal entries ordered across memory
segments. A multi-key change records an intent first. Recovery finishes
any remaining intents before it rebuilds usage and quota counts. The counts
that a clean shutdown saved are removed durably before the next startup
accepts a change, so a crash never leaves outdated counts behind.

If a metadata write fails and the server is certain that it stored nothing,
the container continues to work. If the outcome is uncertain, the container
refuses changes and reclaims no space until the server restarts. Blobs stay
readable. The restart recovers the change or the state before it.

### Damaged records

The server logs a metadata record that it cannot read and continues without
it. After a clean shutdown, startup does not read blob, version or part
records, so the server logs damage there when a request or maintenance first
reads the record. Startup still fails if the metadata directory or the container
ID sequence is missing, or if ZoneTree cannot open its own files.

| Damaged record | Effect | How to clear it |
| --- | --- | --- |
| Blob or older version | Reading it fails with `BlobCorruptionException`. Listings leave it out. Older versions of the blob stay readable. | Delete or overwrite the blob, or delete the version. |
| Part of an unfinished upload | The upload does not list the part and cannot complete. | Upload the part again. |
| Part of a completed or append blob | Reading that part fails. | Delete or overwrite the blob. |
| Staged blob | Reading it fails. | It expires one `StageLifetime` after startup finds the damage. |
| Unfinished upload | Listed without a name. Its parts stay, even with a retention rule for idle uploads. | Resume it by ID and abort it. |
| Volume | Rebuilt from the volume file at startup. | Nothing to do. |
| Temporary extent copy | Skipped. If the volume lost the bytes too, reading that blob reports corruption. | Restore the blob if its bytes are lost. |
| Container catalog entry | The container is unavailable and backups leave it out. Its records and files stay on disk. | Restore a backup. |
| Login | The user cannot sign in. | Create the user again, or [reset the password offline](ztblobd.md#offline-recovery). |

If startup counts the records after a crash and finds a damaged blob, version,
part or staged blob, it cannot tell which volume bytes that record owns. The
container then deletes no volumes, so it frees no disk space until every such
record is deleted, overwritten or expired. Reads and writes continue. A warning
in the log gives the number of damaged records.

If a record is damaged after it was counted, replacing it leaves its old size
in the usage counts until startup next counts the records.

### Write durability

| `Storage.Synchronous` | When a blob write succeeds | After a power failure |
| --- | --- | --- |
| `normal` (default) | ZoneTree has appended the write to the shared WAL. It survives a server process crash. | Recent writes since the last disk sync can be lost. |
| `full` | The WAL has reached disk. Concurrent writes can share a sync. | Acknowledged writes survive. |

ZoneTree checks for pending writes every 500 ms by default. Scheduling and disk
latency can extend that interval. For a guaranteed boundary, await a batch of
writes and then [call `SyncWalAsync()`](client.md#make-a-batch-durable). A
successful sync covers all writes completed before the call, across containers.
It leaves the mutable segment open and does not start a checkpoint.

The policy covers uploads, multipart operations, appends, copies, renames,
staging, version changes and deletes. Inline bytes use the WAL with their
metadata. For volume data the server protects each extent before publishing
a reference to it.

- The server can publish an extent after logging a temporary copy in the
  shared WAL. In `full` mode the sync that acknowledges the write also covers
  the copy, so the write waits for one disk sync rather than two. Extents up
  to 64 KiB qualify immediately. For extents over 64 KiB through 512 KiB the
  server uses this path only when the last flush on that volume took at least
  2 ms. A faster flush switches these writes back to waiting for the volume.
- Each recovery record holds the extent header and up to 64 KiB of payload.
  The server logs all blocks before publishing the reference and removes
  them only after a successful volume flush. A WAL sync therefore protects
  the data even during that flush. Startup checks each remaining block,
  rewrites the required ranges and flushes them before removing the copies.
- This reduces time spent waiting for disk at the cost of writing the payload
  twice. Pending copies share a 32 MiB budget per database. In `full` mode
  extents over 64 KiB get no copy once 4 MiB is pending, as a shared flush is
  faster on a busy disk. Larger extents and writes over budget wait for the
  volume flush before publication. So do batch uploads and compaction in
  `full` mode, as their extents share a flush.
  A failed background flush leaves the copies in place and switches subsequent
  writes to direct flushing until restart.

Concurrent writes to one volume share flushes. A background batch can gather
up to 8 MiB or wait up to 5 ms. A direct writer wakes it immediately. After
a slow direct flush the next batch can wait up to 1 ms for concurrent writers
to return, skipping the wait when the group fills or 1 MiB is ready.
Writes completed during a flush belong to a later batch.

Catalog changes, including permissions and container deletion, and changes to
stored accounts always wait for a sync. Compaction syncs replacement references
before retiring old storage. These syncs can also make earlier blob writes durable.

### Concurrency and deletion

Independent blob requests can run concurrently in the same container.
The following table shows which operations can make one another wait.

| Scope | What shares the lock or queue | What can continue |
| --- | --- | --- |
| Blob or upload key | Mutations take ZoneTree locks on container-prefixed keys. A blob and its versions share a lock. Rename locks both names together. Completion locks the upload and destination together. | Reads and mutations on other lock stripes. ZoneTree orders multi-key locks and handles collisions. |
| Append target | Appends to one name queue from the start of the append through commit or abort. A disconnect lets an active operation finish before releasing its turn. | Appends to other names. |
| Container catalog | Catalog writers serialize changes through WAL sync. Backup holds the writer gate while capturing the snapshot and volume references. | Requests read an immutable catalog snapshot. Backup releases the gate before copying files. |
| Accounts and connections | Account changes and session registration share a gate so registration rechecks the login after authentication. Each connection protects its own list of pending transfers. | Credential lookups read a snapshot. Blob requests read their session's current grants. |
| Volume writer | Opening a new volume takes a container writer lock. Reserving an offset takes a short lock on the current volume. File handles and flush batches have their own synchronization. | Writers reserve disjoint ranges and release the reservation lock before writing or flushing data. |
| Reader leases | Each container protects its lease expiry queue and reference counts. Maintenance claims an unused volume or multipart version before removing it. | Storage I/O runs outside the lease lock. Inline reads, inline copies and volume ranges of up to 256 KiB skip leases. |
| Maintenance calls | A short lock tracks active maintenance calls during shutdown. | Normal requests and background merges run independently of this lock. |
| Background work | One blob maintenance round runs at a time. Deleted containers share a cleanup queue. Backups run one at a time and coordinate snapshot capture with removal of retired volumes. | Ordinary requests continue during scans, file copies and reclamation. |

A write reserves growth in bytes and blob count together with one atomic
update. This includes writes admitted while quotas are disabled, so a newly
enabled quota includes outstanding reservations. Equal-size overwrites with
no change in blob count skip this update. Failed writes return reserved
capacity. A delete or shrink frees capacity at commit.

Each volume tracks live bytes independently. Compaction can retire only a
sealed volume with zero live bytes. Retirement and new references compete
for the same atomic counter. If a change spans several volumes and one has
already retired, the server rolls back the references it just acquired.

A range of up to 256 KiB arrives with the download's reply. The server holds
its volumes only while it reads them. Larger downloads, and those of multipart
and append blobs, renew protection for the volumes and versions they use.
A renewal counts each resource once per lease. Maintenance expires abandoned
leases even when there is nothing to reclaim. Server-side copies and backups
keep their references until completion, cancellation or failure, regardless
of the client lease timeout.

Deleting a container retires its ID. An operation holds a reference to each
container it uses, including the source of a copy. A backup holds references
to the containers whose data it includes. Background cleanup waits for those
references to drain before reclaiming the deleted container's keys and volumes.
Work in other containers can continue. Recreating the same name assigns a
new ID. Startup retries unfinished cleanup.

## Storage settings

The [daemon configuration](ztblobd.md#configuration) shows the default values.
The embedded server uses [BlobStorageOptions](../src/ZoneTree.BlobStorage.Server/BlobStorageOptions.cs).

| Setting | Default | Behavior |
| --- | --- | --- |
| `Synchronous` | `normal` | Use `full` to wait for the WAL to reach disk on every blob write. In an embedded host use `SynchronousMode.Full`. |
| `VolumeSize` | 1 GiB | Target per volume, minimum 8 MiB. Sealed volumes are eligible for compaction. |
| `InlineSize` | 4 KiB | Store small blobs with metadata. Set to 0 for volumes or up to 64 KiB. |
| `CompactionThreshold` | 0.5 | Automatic compaction considers a sealed volume once this fraction is unused. Range 0.05 through 1. |
| `CompactionInterval` | 1 minute | Delay between compaction and orphan-part cleanup rounds. |
| `DownloadLease` | 1 minute | Renewable protection for an active reader's volumes and parts. Minimum 1 second. |
| `StageLifetime` | 1 day | Time from staging to eligibility for expiry. Minimum 1 second. |
| `StageSweepInterval` | 1 hour | Delay between sweeps that delete expired stages and apply the containers' [retention rules](client.md#delete-old-versions-and-idle-uploads). |

A sweep reads the keys of all earlier versions and the records of all pending
uploads in containers that have a rule for them. It reads nothing in other
containers. The first sweep runs one `StageSweepInterval` after startup. A
restored backup keeps the original times and rules, so that sweep can delete
versions that have become too old. To keep them, remove the rules before then.

Allow free space for compaction and backups. The container's logical quota
counts current and staged bytes, retained versions and pending upload parts.
Versions do not count toward the blob count. Reclaimed space can lag logical
deletes while a reader has a lease or the volume is still open. Inspect
`GetStatisticsAsync()` and the administrator's `GetServerStatisticsAsync()`
to compare logical usage and stored volume bytes, or collect both as
[metrics](metrics.md#storage).

### Metadata engine settings

All containers and persisted accounts share these settings. The server applies
them when it opens the tree. Segment limits count metadata records, including
inline objects, versions and upload parts. They are independent of volume size.
An embedded host can use the same `BlobStorageOptions` for `InitializeAsync`,
`RestoreAsync` and `ZoneTreeBlobServerOptions.Storage`. Use a nested initializer
to retain the defaults for fields you omit.

```csharp
var storage = new BlobStorageOptions
{
    DiskSegmentOptions = { KeyCacheSize = 4096 },
    MaintainerOptions = { PeriodicCompactionInterval = TimeSpan.FromMinutes(30) }
};
```

| Under `Storage` | Default | Behavior |
| --- | --- | --- |
| `MutableSegmentMaxItemCount` | 1,000,000 | Rotate a full mutable segment. Minimum 1,000. |
| `DiskSegmentMaxItemCount` | 20,000,000 | Move a larger merged disk segment to the bottom level. Minimum 10,000. |

| Under `Storage.DiskSegmentOptions` | Default | Behavior |
| --- | --- | --- |
| `Mode` | `MultiPartDiskSegment` | Reuse parts across merges or select `SingleDiskSegment`. |
| `CompressionMethod`, `CompressionLevel` | `Zstd`, 1 | Compress metadata disk blocks. `None` disables compression. |
| `CompressionBlockSize` | 4 MiB | Disk block size, from 1 to 64 MiB. |
| `MaximumRecordCount`, `MinimumRecordCount` | 3,000,000 and 1,500,000 | Upper and lower targets per disk segment part. |
| `KeyCacheSize`, `ValueCacheSize` | 1,024 each | Entries in the circular key and value caches. |
| `KeyCacheRecordLifetime`, `ValueCacheRecordLifetime` | 10 seconds each | Lifetime of cached keys and values. |
| `MaterializedEntryCacheSize` | 65,536 | Cache materialized groups of entries. Zero disables this cache. |
| `SearchHintPrefetchSize` | 16 | Read ahead on sequential lookups. Zero disables hints. |
| `DefaultSparseArrayStepSize` | 64 | Sample every 64th record. Denser sampling keeps more keys and values in memory, including inline bytes. Zero disables sampling. |

| Under `Storage.MaintainerOptions` | Default | Behavior |
| --- | --- | --- |
| `MergeThreshold` | 0 | Start a merge on rotation when frozen records exceed this count. |
| `MaximumReadOnlySegmentCount` | 64 | Also start a merge when frozen segment count exceeds this limit. |
| `MinimumBottomSegmentsToMerge` | 4 | Minimum number for automatic size-tiered merges. Below 2 disables them. |
| `BottomSegmentsSizeRatio` | 2 | Include an older segment if its record count is at most this multiple of the combined newer segments. |
| `EnableInactiveCacheCleanup` | true | Release inactive blocks and expired cached records. |
| `BlockCacheLifetime` | 1 minute | Retention of unread blocks. |
| `InactiveBlockCacheCleanupInterval` | 30 seconds | Interval between cleanup passes. |
| `EnablePeriodicCompaction` | true | Rotate partially filled memory segments and start a merge to limit WAL replay at startup. |
| `PeriodicCompactionInterval` | 1 hour | Time between automatic metadata checkpoints. The separate `CompactionInterval` controls blob volumes and orphan parts. |

| Under `Storage.WriteAheadLogOptions` | Default | Behavior |
| --- | --- | --- |
| `CompressionMethod`, `CompressionLevel` | `None`, 1 | The journal defaults to uncompressed writes. The level applies with `Zstd`. |
| `CompressionBlockSize` | 256 KiB | Journal block size, from 1 KiB to 16 MiB. |
| `MaximumChunkSize` | 64 MiB | Target uncompressed journal chunk size. A larger record stays together. |

The journal always uses ordered shared mode. Checkpointing transfers records
to disk segments so ZoneTree can reclaim obsolete journal chunks. Heavy
overwrites can generate a long journal even with few distinct keys.

### Storage maintenance

The [maintenance API](../src/ZoneTree.BlobStorage/BlobMaintenance.cs) is
available on the embedded host and to authenticated administrators. All
operations affect the whole server. Blob transfers can continue during
merges. New writes can populate the next mutable segment during a checkpoint.

| Method on `client.Maintenance` or `server.Maintenance` | `ztblobd` command | Effect |
| --- | --- | --- |
| `GetStatusAsync()` | `maintenance status` | Inspect merge activity and segment counts. |
| `EvictToDiskAsync()` | `checkpoint` | Rotate the mutable segment and start a merge. |
| `CheckpointAsync()` | `checkpoint --wait` | Checkpoint and wait for frozen segments to reach disk. |
| `StartMergeAsync()` | `maintenance merge` | Start merging already frozen memory segments. |
| `StartBottomSegmentsMergeAsync(0, 1)` | `maintenance merge-bottom --from 0 --to 1` | Start merging the two newest bottom segments. Indexes are inclusive. |
| `MergeAllBottomSegmentsAsync()` | `maintenance merge-all` | Merge all current bottom segments and wait. |
| `CompactAsync()` | `compact` | Compact volumes, then checkpoint and merge metadata including the new volume references. |
| `CompactMetadataAsync()` | `compact --metadata-only` | Checkpoint metadata, including inline blobs, and merge bottom segments. |
| `CompactVolumesAsync()` | `compact --volumes-only` | Reclaim fragmented volumes without requesting a metadata checkpoint or merge. |
| `WaitForBackgroundThreadsAsync()` | `maintenance wait` | Wait for active merges and follow-up merges. |
| `TryCancelBackgroundThreadsAsync()` | `maintenance cancel` | Request cancellation of active merges. Future merges can still start. |

Manual volume compaction runs one pass over all containers. It cleans up
orphaned parts and copies live extents out of fragmented volumes even below
`CompactionThreshold`. It also seals a fragmented open volume if its writer is
idle. Clean volumes and volumes with pending writes are skipped. The usual
safeguards for damaged records and unfinished changes still apply. Stage
expiration and retention rules run on their own schedule.

Allow enough free space for the copies. A small hole can require copying
nearly a whole volume. Once a volume retires, the container's `StoredBytes`
excludes it. The server's `StoredBytes` still includes its file until a later
pass can delete it. Deletion waits for the `DownloadLease` grace period
(default one minute) and for readers and backups to release the file.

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

Reference `ZoneTree.BlobStorage.Server` to host the server and
`ZoneTree.BlobStorage.Client` to connect. If you already ran
`ztblobd init --data ./data`, stop the daemon and use `./data/storage`
as the embedded server's `DataDirectory`. The app reads the same accounts,
container grants and blobs. It supplies its own listeners and TLS settings.

### Listener authentication and drain

The embedded host supports the same [access settings](ztblobd.md#anonymous-access-and-unencrypted-tcp)
as the daemon. For a local store with no accounts, enable anonymous access
and creation explicitly. The embedded host retains its administrative APIs.

```csharp
await using var host = await ZoneTreeBlobServer.StartAsync(new()
{
    DataDirectory = "./shared",
    Users = [],
    AllowAnonymousAccess = true,
    AllowAnonymousContainerCreation = true
});
```

This example uses loopback. For unencrypted TCP on another address,
set `AllowUnencryptedTcp = true` on both the server and client.

Set `UnixPeerLogins = true` to bind Unix socket access to Linux account
names. For TCP, set `TlsCertificate`, add trusted client authorities to
`TlsClientCertificateRoots` and choose `TlsClientCertificateMode` from
`ZoneTreeBlobClientCertificateMode`. The [daemon policies](ztblobd.md#mutual-tls)
apply to embedded listeners too. Keep certificates alive for the lifetime
of the host. Use `ZoneTreeBlobUser.CreateForCertificate(name)` to supply
a certificate-only account in `Users`.

Set `DrainTimeout` to change the 30-second default. Call
`await server.DrainAsync()` before disposal to initiate a graceful stop.
To honor a remote administrator's drain, await `server.Drained` and dispose
the server when it completes. Both tasks report how many busy connections
were interrupted. Repeated host calls share the first deadline. Direct
disposal still shuts down immediately and waits for handler cleanup.

### First administrator

Skip this step for a directory with existing accounts. For a new store,
call `InitializeAsync` once before starting the server. It saves the
administrator's SCRAM-SHA-256 verifier and grants in the shared ZoneTree.
It refuses to overwrite existing accounts.

```csharp
using ZoneTree.BlobStorage.Server;

var password = Environment.GetEnvironmentVariable("ZTBLOB_PASSWORD")
    ?? throw new InvalidOperationException("Set ZTBLOB_PASSWORD.");
await ZoneTreeBlobServer.InitializeAsync("./data/storage",
    ZoneTreeBlobUser.Create("admin", password, isAdmin: true));
```

`ZoneTreeBlobServer.RestoreAsync(backup, newDataDirectory)` restores blobs
and grants into an unused directory. Backups exclude logins. To use persisted
accounts after a programmatic restore, initialize the first administrator in
`newDataDirectory`. The `ztblobd restore` command already does this.

### Start the server

Omit `Users` to load persisted accounts on each start. Only the client needs
the password in this example.

```csharp
using System.Net;
using ZoneTree.BlobStorage.Client;
using ZoneTree.BlobStorage.Server;

await using var server = await ZoneTreeBlobServer.StartAsync(new()
{
    DataDirectory = "./data/storage",
    EndPoints = [new IPEndPoint(IPAddress.Loopback, 0)]
});
await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
{
    Port = ((IPEndPoint)server.LocalEndPoints[0]).Port,
    UserName = "admin",
    Password = Environment.GetEnvironmentVariable("ZTBLOB_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTBLOB_PASSWORD.")
});
var files = await client.GetOrCreateContainerAsync("files");
Console.WriteLine(files.Name);
```

| `ZoneTreeBlobServerOptions.Users` | Accounts accepted at startup |
| --- | --- |
| Omitted or `null` | Open existing storage and load persisted logins. An empty store of logins requires anonymous access. |
| Nonempty list | Use only the supplied logins for this run. Stored logins stay unchanged. |
| Empty list | Start without named accounts for this run. Requires `AllowAnonymousAccess`. |

For externally managed logins, supply `Users` on each start. You can load
verifiers with `ZoneTreeBlobUser.FromCredential`. Container grants follow
case-sensitive names, including when you supply a temporary login.

The embedded host can [manage users online](client.md#manage-accounts-online)
through `server.CreateUserAsync`, `server.GetUsersAsync` and the other
`IBlobUserManagement` methods. With persisted accounts, a successful change
is synced to the shared WAL. With a supplied `Users` list, changes to
logins last for that run only. Container grants are always persistent, so
deleting a temporary account also removes its explicit container grants.
Use `DisconnectUserAsync` to end sessions while preserving those grants.

### Metrics

The server reports to the .NET meter `ZoneTreeBlobServer.MeterName`, which
OpenTelemetry can collect. `server.WriteMetrics(output)` writes the same metrics
as Prometheus text for an endpoint of your own. Set `ContainerMetrics` to include
each container. See [examples](metrics.md#collect-from-an-embedded-host).

### Switch to the daemon

Dispose the embedded server before running `ztblobd run --data ./data` or
[offline recovery](ztblobd.md#offline-recovery). If the app created the store,
create `./data/ztblobd.json` once with `{}` for the default loopback listener
or supply a [configuration file](ztblobd.md#configuration) with `--config`.
Keep any existing configuration. Skip `ztblobd init` for an existing store.
