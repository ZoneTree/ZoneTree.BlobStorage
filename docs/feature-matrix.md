# Feature matrix

[Overview](../README.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md) · [Storage and recovery](storage.md) · [Backup and restore](backup.md) · [Client encryption](encryption.md) · [Metrics](metrics.md) · [Build and release](releasing.md)

ZoneTree.BlobStorage runs on **one Linux or Windows server**. Both `ztblobd` and an embedded .NET 11 host run the same engine. One process owns the storage directory at a time. Multiple clients can connect concurrently.

## Where to find each feature

Each column shows the **direct entry point**. A dash means that interface has no direct operation. In particular, an embedded application uses `ZoneTreeBlobClient` to work with blobs, even when the server runs in the same process.

| Capability | .NET client | Embedded server | `ztblobd` CLI |
| --- | --- | --- | --- |
| [Initialize storage](#hosting-and-connections) | — | `InitializeAsync` | `init` |
| [Start and stop a host](#hosting-and-connections) | — | `StartAsync`, `DisposeAsync` | `run`, systemd, Windows service |
| [Graceful drain](ztblobd.md#graceful-drain) | `DrainAsync` | `DrainAsync`, `Drained`, `DrainTimeout` | `drain --timeout <seconds>` |
| [Connect and authenticate](#hosting-and-connections) | `ConnectAsync` | Configure listeners | Configure listeners |
| [Containers, permissions and quotas](#containers-and-access) | `IBlobStorage` | Via client | `container`, without quotas and retention |
| [Read, write, browse, copy and rename](#blob-operations) | `IBlobContainer` | Via client | [`blob`](command-line.md) |
| [Multipart uploads, append and staging](#multipart-uploads-append-and-staging) | `IBlobContainer`, `IBlobUpload` | Via client | — |
| [Version history and recovery](#version-history) | `IBlobContainer` | Via client | `blob list --versions`, `blob restore` |
| [Encrypt blobs in the application](#client-encryption) | `WithEncryption` | Via client | `blob --key-file` |
| [Manage live accounts](#accounts-and-sessions) | `IBlobUserManagement` | `IBlobUserManagement` | `user` subcommands |
| [Recover a password offline](#accounts-and-sessions) | — | — | `user --user <name>` |
| [Inspect usage and activity](#statistics-and-limits) | Container and server statistics | `ConnectionCount` | `status`, `logs` |
| [Collect metrics](metrics.md) | — | `WriteMetrics`, meter `ZoneTree.BlobStorage.Server`, `ContainerMetrics` | `--metrics-listen`, `--metrics-token-file`, `--metrics-containers` |
| [Create and manage backups](#backup-and-restore) | `client.Backups` | `server.Backups`, `Backup` options | `backup`, `Backup`, `--backup-*` |
| [Pull backups of another server](#backup-and-restore) | — | `BlobBackupLocation.PullAsync`, `Pulls` | `backup pull`, `Pull` |
| [Restore into a new directory](#backup-and-restore) | — | `BlobBackupLocation.RestoreAsync` | `restore` |
| [Configure storage](storage.md#metadata-engine-settings) | — | `BlobStorageOptions` | `Storage`, `--storage-*`, `ZTBLOBD_STORAGE_*` |
| [Sync completed writes](storage.md#write-durability) | `client.SyncWalAsync()` | `server.SyncWalAsync()` | `sync-wal` |
| [Storage maintenance](storage.md#storage-maintenance) | `client.Maintenance` | `server.Maintenance` | `checkpoint`, `compact`, `maintenance` |
| [Install, operate and upgrade services](#services-and-cli) | — | — | Named systemd or Windows services |
| [Packages and release verification](#packages-and-releases) | Client library | Server library | Native tool and archive |
| [Scope and exclusions](#scope-and-exclusions) | ZoneTree blob protocol | Single owner | Single owner per root |

## Hosting and connections

[Embedded example](storage.md#embed-the-server) · [Foreground startup](ztblobd.md#start-in-the-foreground) · [Client connection](client.md#connect-once) · [TLS](ztblobd.md#tls)

| Feature | Entry point or setting | Behavior |
| --- | --- | --- |
| First administrator | `ztblobd init` or `ZoneTreeBlobServer.InitializeAsync` | Creates the first enabled administrator. Initialization refuses existing accounts. |
| Shared data and logins | `--data ./data` and `DataDirectory = "./data/storage"` | Stop the current host before switching. Each host supplies its own listeners and TLS settings. |
| Client endpoint | `ZoneTreeBlobClientOptions.Host`, `Port`, `UnixSocket` | Select a DNS name or IP address and port, or a Unix socket path. |
| TCP listeners | `EndPoints`, repeated `--listen`, `--port` | Defaults to `127.0.0.1:7800`. Supports IPv4, IPv6, multiple listeners and port zero for an assigned port. |
| Unix domain sockets | `UnixSocket`, `--unix`, `--listen unix:/path` | Local socket alone or alongside TCP. The client uses its configured socket in preference to TCP. |
| Listener discovery and activation | `LocalEndPoints`, `ListenSockets` | Inspect bound addresses. Pre-opened sockets replace configured endpoints. |
| TCP encryption | `UseTls`, `TlsCertificate`, PEM certificate and key or PKCS#12/PFX | TLS is required outside loopback by default. The client uses the host name for certificate validation. |
| [Unencrypted TCP](ztblobd.md#anonymous-access-and-unencrypted-tcp) | `AllowUnencryptedTcp` on both ends | Explicitly allow plaintext on a trusted network. Login policy is independent. |
| [Anonymous connections](client.md#anonymous-connections) | Server `AllowAnonymousAccess`, client `Anonymous` | Only `Everyone` grants apply. `AllowAnonymousContainerCreation` separately enables creating containers. |
| [Mutual TLS](ztblobd.md#mutual-tls) | `TlsClientCertificateMode`, `TlsClientCertificateRoots`, `TlsClientCertificate` | Require a trusted client certificate. VerifyFull binds its name to the account. |
| [Linux peer login](ztblobd.md#linux-peer-login) | `UnixPeerLogins`, `--unix-peer-logins` | Linux only. Match the kernel peer UID to an enabled Linux-named account on Unix sockets. |
| Login | `UserName`, `Password`, `ConnectTimeout` | SCRAM-SHA-256 with a server signature, salted verifiers and per-name backoff after failures. The default client handshake timeout is 15 seconds. |
| Concurrent operations | `ZoneTreeBlobClient`, `CancellationToken` | Share one client across concurrent calls. Dispose clients and download streams when finished. |
| Capacity | `MaxConnections`, `MaxUploadsPerConnection` | Defaults to 1,024 connections per listener and a limit of 128 per connection for active piece writers and temporary uploads. |
| [Request concurrency](ztblobd.md#connection-limits) | `MaxConcurrentHandlers` | 256 general handlers per connection by default, configurable from 1 to 1,024. Dedicated handlers keep lease, status and upload operations moving. |
| Small requests | PureGate.Socket scoped requests | Selected operations can reuse a request and up to 4 KiB of input per connection. Concurrent requests proceed independently. |
| Message limits | Client and server | 128 MiB per message including 4 KiB of reserved header space. Large uploads and downloads stream through pooled buffers on the same connection. |
| Shutdown | Ctrl+C, SIGTERM, `drain`, `DisposeAsync` | The daemon gives active work 30 seconds by default. Embedded hosts can drain before disposal. |

## Containers and access

[Storage interface](../src/ZoneTree.BlobStorage/IBlobStorage.cs) · [Permission model](../src/ZoneTree.BlobStorage/BlobPermissions.cs) · [Examples](client.md#permissions-and-quotas)

**Read**, **Write** and **Administer** are independent container grants. **Any** means at least one of the three. A **server administrator** has all container rights. **CanCreate** is a server grant for creating containers, and **CanBackUp** one for pulling backups of the whole server.

| Feature | Client method | Access and behavior |
| --- | --- | --- |
| Create | `CreateContainerAsync` | A named creator needs CanCreate or server administrator rights and gets all permissions by default. Anonymous creation defaults to Read and Write for everyone. |
| Open | `GetContainerAsync` | Any. Returns an `IBlobContainer` bound to the container's identity. |
| Open or create | `GetOrCreateContainerAsync` | Any on an existing container. Creation rights when missing. Options apply at creation. |
| Discover | `GetContainerNamesAsync` | Returns visible names in ordinal order. |
| Inspect settings | `GetContainerPropertiesAsync` | Any. Returns name, versioning, quota, retention rules and backup exclusion. |
| Build and inspect permissions | `ObjectPermissions.Private`, `Of`, `Validate` | Create a private grant set, compute a principal's combined grants or validate the rules locally. |
| Read or replace grants | `GetContainerPermissionsAsync`, `SetContainerPermissionsAsync` | Administer. Named grants add to `Everyone`. Replacement applies to subsequent requests on existing connections. |
| Set quotas | `SetContainerQuotaAsync` | Administer. Set `MaximumBytes`, `MaximumBlobs` or both. Pass `null` to remove limits. Lowering a quota keeps existing data. |
| Toggle versioning | `SetContainerVersioningAsync` | Administer. Turning it off preserves existing history. |
| [Set retention rules](client.md#delete-old-data-automatically) | `SetContainerRetentionAsync`, `BlobContainerOptions.Retention` | Administer. Set `Expiration`, `MaximumVersions`, `MaximumVersionAge`, `MaximumUploadIdleTime` or any combination. Pass `null` to remove the rules. |
| Exclude payloads from backup | `BlobContainerOptions.ExcludedFromBackups` | Creation option. Restore recreates the empty container with its settings and grants. |
| Delete | `DeleteContainerAsync` | Administer. Removes the container and its contents. Reusing the name creates a new identity. |

## Blob operations

[Transfers](../src/ZoneTree.BlobStorage/BlobTransfers.cs) · [Conditional requests](client.md#write-read-a-range-and-update-safely) · [Copy and browsing](client.md#copy-rename-and-browse)

| Feature | Method or option | Access and behavior |
| --- | --- | --- |
| Create or overwrite | `UploadAsync` | Write. Accepts a stream or `ReadOnlyMemory<byte>`. Readers see a complete version. |
| [Upload many blobs](client.md#upload-many-small-blobs) | `UploadManyAsync` | Write. Small blobs share requests. Each blob has its own options and is stored on its own. `BlobUploadManyException` reports every outcome if some are refused. |
| Content type and custom metadata | `BlobUploadOptions.ContentType`, `Metadata` | Supply with a write. Copy can preserve or replace them. |
| Inspect without downloading | `GetPropertiesAsync` | Read. Returns size, version tag, checksum, timestamps, content type, metadata and append status. |
| Stream or read a byte range | `DownloadAsync`, `Offset`, `Length` | Read. The returned `BlobDownload` exposes the selected range, properties and a forward-only stream. An open download keeps its version across overwrites. |
| [Read many blobs](client.md#read-many-small-blobs) | `DownloadManyAsync` | Read. Small blobs share replies. Items follow the order of the names, and a missing blob gives an item without a download. |
| Conditional reads and writes | `BlobConditions.IfMatch`, `IfNoneMatch` | Use a version tag or `*` for existence checks. Helpers include `CreateOnly` and `IfVersion`. A failed condition raises `BlobConditionFailedException`. |
| Server-side copy | `CopyAsync`, `SourceContainer`, `SourceVersionTag` | Read on source and Write on destination. Copy within or across containers on this server. Source and destination conditions are independent. |
| Rename | `RenameAsync` | Write. Changes the name within a container, keeps the version tag and avoids moving the bytes. Supports conditions on both names. |
| Delete current blob | `DeleteAsync` | Write. Supports conditions. Returns false when absent without a conflicting condition. |
| [Delete many blobs](client.md#delete-many-blobs) | `DeleteManyAsync` | Write. Deletes share requests. Each blob can have its own conditions and is deleted on its own. `BlobDeleteManyException` reports every outcome if some are refused. |
| [Expire blobs automatically](client.md#expire-blobs) | `Expiration`, `BlobExpirationRule` | Off by default. Deletes blobs under a prefix once they reach an age. With versioning they become earlier versions. |
| Browse one page | `ListAsync` | Read. Set `Prefix`, `Delimiter` and `PageSize` to group results. Resume with `ContinuationToken`. |
| Enumerate all matches | `EnumerateAsync` | Read. Asynchronously traverses pages in name order with an optional prefix. |
| Handle errors | [Exception types](../src/ZoneTree.BlobStorage/BlobExceptions.cs) | Distinguish missing containers, blobs and uploads, duplicate containers, failed conditions, quota violations and corruption. |

## Multipart uploads, append and staging

[Multipart example](client.md#resume-a-multipart-upload) · [Part contracts](../src/ZoneTree.BlobStorage/BlobUploads.cs) · [Append and stage examples](client.md#append-and-stage)

| Feature | Method or option | Access and behavior |
| --- | --- | --- |
| Begin a resumable upload | `BeginUploadAsync` | Write. Saves an upload ID and checks conditions at start and completion. The previous blob stays visible until commit. |
| Resume or discover uploads | `ResumeUploadAsync`, `EnumerateUploadsAsync` | Write. Resume by ID after reconnect, restart or a client change. Filter unfinished uploads by prefix. |
| Upload or replace parts | `UploadPartAsync` | Write. Send numbered streams or memory buffers concurrently in any order. Reusing a number replaces that part. |
| Inspect parts | `GetPartsAsync` | Write. Returns part numbers, sizes and checksums in number order. |
| Publish selected parts | `CompleteAsync` | Write. Use all parts or specify an ascending subset. Completion discards omitted parts. |
| Abandon an upload | `AbortAsync` | Write. Discards pending parts. Repeating an abort is safe. |
| [Abort idle uploads automatically](client.md#delete-old-data-automatically) | `MaximumUploadIdleTime` | Off by default. Aborts an upload that stored no new part for this long. |
| Append records | `AppendAsync`, `ExpectedSize` | Write. The first call creates an append blob. Appends serialize per blob. Adding bytes changes the version tag. Check the expected byte offset to detect competing writes. |
| Append restrictions | `BlobProperties.IsAppendBlob` | Blobs created by ordinary uploads cannot be appended to. An upload can replace an append blob. Later appends keep the original content type and metadata. |
| Stage unnamed content | `StageAsync` | Write. Accepts a stream or memory. Returns a reference, properties and expiry time. Staging takes no write conditions. |
| Share and read a stage | `BlobReference.ToString`, `Parse`, `TryParse`, `GetPropertiesAsync`, `DownloadAsync` | Read on the referenced container. A reference identifies the stage and conveys no access rights. Range reads are supported. |

## Client encryption

[Guide](encryption.md) · [Encryption tests](../tests/ZoneTree.BlobStorage.Tests/EncryptionTests.cs)

| Feature | Method or option | Access and behavior |
| --- | --- | --- |
| Encrypt a container | `WithEncryption`, `BlobEncryptionKey` | Encrypts contents, content types and metadata with AES-256-GCM in the application. The server never gets the key. Blobs that are not encrypted are read as they are. |
| Hide names | `BlobEncryptionOptions.NameKey` | Off by default. Encrypts each folder and name on its own. Prefixes are whole folders, and listings are not in name order. |
| Partial downloads | `DownloadAsync`, `Offset`, `Length` | Gets and checks only the pieces of 64 KiB that the range needs. |
| Change the key | `OlderKeys`, `ChangeKeyAsync` | Read and Write. Older keys still read. The change covers earlier versions and moves no contents. |
| Detect tampering | `BlobDecryptionException`, `BlobCorruptionException` | Encrypted contents that were changed, cut off or swapped fail. The server can still delete a blob, give an earlier version or put an unencrypted one in its place. |
| Limits | — | No appends. Copy and rename need Read too. A lost key loses the blobs. |

## Version history

[History example](client.md#read-and-restore-history) · [Version tests](../tests/ZoneTree.BlobStorage.Tests/BlobVersionTests.cs)

| Feature | Method or setting | Access and behavior |
| --- | --- | --- |
| Retain replaced content | `BlobContainerOptions.Versioning` | Opt in at creation or enable later. Overwrites retain earlier content. Deleting the current blob adds a delete marker. |
| Browse history | `EnumerateVersionsAsync` | Read. Filter by prefix. Each name lists its current version first, then older versions and delete markers, newest first. |
| Read a specific version | `GetPropertiesAsync(name, versionTag)`, `BlobDownloadOptions.VersionTag` | Read. Retrieve properties, full content or a range. Delete markers have no downloadable content. |
| Restore a version | `RestoreVersionAsync` | Write. Makes an earlier version current, optionally checking conditions. A delete marker cannot be restored. |
| Permanently remove history | `DeleteVersionAsync` | Write. Removes one earlier version or delete marker. For the current version use `DeleteAsync`. |
| [Delete old history automatically](client.md#delete-old-data-automatically) | `MaximumVersions`, `MaximumVersionAge` | Off by default. Keeps the newest versions of each blob, or those replaced recently. Current versions always stay. |
| Rename with history | `RenameAsync` | Write. Earlier versions stay under the old name. With versioning enabled the old name receives a delete marker. |

## Accounts and sessions

[Account API](client.md#manage-accounts-online) · [Daemon commands](ztblobd.md#accounts) · [Account tests](../tests/ZoneTree.BlobStorage.Tests/OnlineUserTests.cs)

Both `ZoneTreeBlobClient` and `ZoneTreeBlobServer` implement [`IBlobUserManagement`](../src/ZoneTree.BlobStorage/IBlobUserManagement.cs). Remote calls require an enabled server administrator. The embedded host can call the API directly. Prefix each command below with `ztblobd` and supply the data root or endpoint configuration.

| Feature | .NET method | Online command | Effect |
| --- | --- | --- | --- |
| List accounts | `GetUsersAsync` | `user list` | Returns names, grants and disabled status. Credentials stay private. |
| Create | `CreateUserAsync` | `user create <name>` | Defaults to no server grants. Duplicate names are rejected. |
| Create a certificate-only login | `CreateCertificateUserAsync` | `user create <name> --certificate-only` | Requires a matching certificate over VerifyFull TCP. Setting a password converts the account to SCRAM. |
| Rotate password | `ChangePasswordAsync` | `user password <name>` | Revokes sessions and preserves grants and disabled status. The client sends a derived SCRAM verifier. |
| Replace server grants | `SetPermissionsAsync` | `user permissions <name>` | Set `--administrator`, `--create-containers` and `--back-up` to true or false. Live sessions use new grants on their next request. |
| Disable login | `DisableUserAsync` | `user disable <name>` | Revokes sessions and blocks new logins. Keeps grants. |
| Enable login | `EnableUserAsync` | `user enable <name>` | Allows the user to reconnect. |
| Force reconnection | `DisconnectUserAsync` | `user disconnect <name>` | Ends current sessions. The same credential can sign in again. |
| Delete | `DeleteUserAsync` | `user delete <name>` | Revokes sessions and removes the account's explicit container grants. Blobs and grants to `Everyone` remain. |

- **Administrator protection** prevents deleting, disabling or demoting the last enabled administrator. When a caller revokes its own session, the client closes after acknowledgement.
- **Embedded credentials** can be derived from a password with `ZoneTreeBlobUser.Create` or loaded from an external SCRAM verifier with `ZoneTreeBlobUser.FromCredential`.
- **Persisted accounts** load by default when `ZoneTreeBlobServerOptions.Users` is omitted or null. A nonempty list overrides logins in memory for that run. An empty list requires anonymous access. Container grant changes remain durable in both modes.
- **[Password files](ztblobd.md#password-files)** can be encrypted for one machine with `ztblobd protect-password`, by systemd and the TPM where available, or by Windows. `--for` makes one for the account of an installed service. Files that other users can read are refused.
- **Password inputs** are separate. Online commands use `--admin-password-file` for the caller and `--password-file` for a new password. Environment variables, hidden prompts and redirected input are also supported.
- **[Offline recovery](ztblobd.md#offline-recovery)** uses `ztblobd user --data <root> --user <name>` with the server stopped. This form resets a password or creates a regular login after administrator initialization.

## Statistics and limits

[Statistics fields](../src/ZoneTree.BlobStorage/BlobStatistics.cs) · [Client limits](client.md#limits) · [Storage settings](storage.md#storage-settings)

| Feature | Method or limit | What counts |
| --- | --- | --- |
| Container statistics | `GetStatisticsAsync` · Read | Current and staged blobs, logical bytes, stored volume bytes, history, pending part bytes and activity counters. |
| Server statistics | `GetServerStatisticsAsync` · Server administrator | Containers, blobs, logical bytes, volume file sizes and volume I/O since startup. |
| Metadata statistics | `Maintenance.GetStatusAsync` · Host or server administrator | Merge activity, records in memory and on disk, frozen segment count and per-bottom-segment record counts. |
| [Metrics](metrics.md) | `/metrics` on `ztblobd`, `WriteMetrics`, .NET meter | Requests and latency by operation, connections, traffic, storage, disk flushes, maintenance and backups. Optionally each container. |
| Connections and diagnostics | `ConnectionCount`, `Logger` | Embedded host access to the total connection count and server diagnostics. |
| Byte quota | `MaximumBytes` | Sum of `Bytes`, `VersionBytes` and `UploadBytes`. Physical space can be reclaimed later. |
| Object quota | `MaximumBlobs` | Current and staged blobs count. Earlier versions do not. |
| Names and metadata | UTF-16 code units | Container name 256, blob name 1,024, content type 8,192, combined metadata keys and values 8,192. |
| Page size | `BlobListOptions.PageSize` | Default 1,000, maximum 5,000 including grouped prefixes. |
| Multipart upload | `BlobLimits.MaximumParts`, `MaximumPartSize` | Parts numbered 1 through 10,000, up to 5 GiB per part. |
| Append blob | `BlobLimits.MaximumAppends` | Up to 50,000 appends, up to 5 GiB each. |

## Storage and durability

[Data layout and recovery](storage.md#data-layout) · [Engine settings](../src/ZoneTree.BlobStorage.Server/BlobStorageOptions.cs) · [Shared storage tests](../tests/ZoneTree.BlobStorage.Tests/SharedMetadataTests.cs)

| Feature | How it works | Setting or trigger |
| --- | --- | --- |
| Shared metadata | One raw ZoneTree stores the catalog, account verifiers and container records. ID prefixes isolate containers. | One maintainer and one shared write-ahead log (WAL) per store. |
| Concurrent mutations | ZoneTree locks the affected container-prefixed keys. Renames and upload completion acquire both keys in one call. | Catalog reads use a snapshot. [Locking and deletion](storage.md#concurrency-and-deletion) |
| Concurrent quota checks | Reserve byte and blob growth together, including writes in progress when a quota is enabled. | Failed writes return reserved capacity. |
| Metadata checkpoints | Rotate the mutable segment and merge frozen records to limit replay. | Hourly by default. `checkpoint --wait` waits for completion. |
| Metadata merges | Start a merge, combine bottom segments, wait for completion or request cancellation. | [Maintenance operations](storage.md#storage-maintenance) |
| Engine tuning | Set segment limits, disk layout, compression, caches and maintainer timers across all containers. | [Metadata settings](storage.md#metadata-engine-settings) apply at open. |
| Blob write durability | `normal` appends to the WAL before replying. Power loss can undo recent writes. `full` waits for disk sync on every write. | `Storage.Synchronous` defaults to `normal`. Temporary WAL copies cover volume extents up to 64 KiB and can cover up to 512 KiB after a slow flush. In `full`, batch uploads flush the volume instead. See [write durability](storage.md#write-durability). |
| Explicit WAL sync | Make all previously completed writes durable across containers without starting a checkpoint. | Any authenticated client or the embedded host. |
| Catalog and account durability | Container settings, permissions and stored logins always wait for WAL sync. | Independent of the blob write policy. |
| Crash recovery | Replay unfinished multi-key changes, recover volumes and rebuild usage counts. After a clean shutdown, saved counts are loaded instead. | Automatic on opening the store. |
| Damaged records | Log a record that cannot be read, start without it and keep any bytes it may own. | Automatic. See [damaged records](storage.md#damaged-records). |
| Inline storage | Small payloads can live with their metadata. | `InlineSize` defaults to 4 KiB. Zero disables inlining. Maximum 64 KiB. |
| Volume storage | Larger payloads occupy checksummed extents in per-container files. | `VolumeSize` targets 1 GiB per file by default. Minimum 8 MiB. |
| Integrity checks | Verify extents and check whole blobs or complete parts as they are read. | Corruption can raise `BlobCorruptionException`. |
| Reader protection | Downloads renew leases on volumes and version parts. Inline reads and ranges of up to 256 KiB arrive with the reply and skip leases, except for multipart and append blobs. Copies and backups hold references until they finish. | `DownloadLease` defaults to one minute. |
| Manual compaction | `CompactAsync()` compacts volumes and metadata. `CompactVolumesAsync()` and `CompactMetadataAsync()` run either step separately. | Administrator or embedded host. Manual volume compaction ignores the automatic threshold and skips pending writes. |
| Automatic space reclamation | Compact eligible sealed volumes, retire old volumes and clean orphaned parts. | `CompactionThreshold` defaults to 50% unused, `CompactionInterval` to one minute. |
| Stage expiration | Background scans release expired stages. | `StageLifetime` defaults to one day, `StageSweepInterval` to one hour. |
| Retention rules | Background scans delete expired blobs and old versions, and abort idle uploads, in containers that have rules. | `StageSweepInterval` defaults to one hour. |
| Interrupted writes | Discard abandoned temporary transfers. Explicit multipart uploads remain resumable. | Disconnect and startup cleanup. |
| Container reclamation | Retire the ID and reclaim records and volumes after operations using that container drain. | Background cleanup retries unfinished drops at startup. |

## Backup and restore

[Setup, schedule and restore](backup.md) · [Backup tests](../tests/ZoneTree.BlobStorage.Tests/BackupLocationTests.cs) · [Pull tests](../tests/ZoneTree.BlobStorage.Tests/BackupPullTests.cs)

| Feature | Entry point | Behavior and boundaries |
| --- | --- | --- |
| Location | `Directory` or `Server` under `Backup`, `BlobBackupLocation` | A directory, or a container on another `ztblobd` over TLS, plain TCP or a Unix socket. Both have the same contents. One storage per location. |
| Incremental backups | `Backups.CreateAsync`, `ztblobd backup` | Server administrator. All containers at one moment while clients continue. Sends only what the location lacks, and continues after an interruption. |
| Pull | `BlobBackupLocation.PullAsync`, `Pulls`, `ztblobd backup pull`, `Pull` | Another machine backs up the server into a local directory over a connection it opens. Needs a login with CanBackUp. The same format, retention and restore. |
| Schedule and retention | `Interval`, `KeepLast`, `KeepDaily`, `KeepWeekly` | Off by default. Catches up after downtime and retries after failures. Named backups stay until deleted. |
| Speed limit | `MaximumBytesPerSecond` | Average rate, from 64 KiB per second. Unlimited by default. |
| Verify, repair and delete | `Backups` or `BlobBackupLocation`, `backup verify --remove-damaged`, `backup delete` | Reads and checks a whole backup. The next backup replaces what was damaged, if the server still has it. For a directory, `--from` needs no server. |
| Restore | `BlobBackupLocation.RestoreAsync`, `ztblobd restore` | Needs only the location. Requires a new target, which appears once it is complete and checked. |
| Exclusions | `ExcludedFromBackups` | Such containers restore empty, with their settings and grants. Logins and `ztblobd.json` are never in a backup. |
| Reestablish access | `InitializeAsync` or `ztblobd restore --admin <name>` | The CLI initializes an administrator. Review restored grants before reusing case-sensitive names. |
| Limits | — | No replication. The server encrypts nothing at rest. Use [client encryption](encryption.md) or an encrypted disk. A loss costs the writes since the last backup. Compacted volumes are sent again. |

## Services and CLI

[Install a service](ztblobd.md#install-a-system-service) · [Windows](ztblobd.md#windows) · [Control an instance](ztblobd.md#control-a-named-instance) · [Upgrade](ztblobd.md#upgrade) · [Configuration](ztblobd.md#configuration)

Commands below follow `ztblobd`. Use `--name <instance>` for a managed system service. Separate instances have independent data directories, processes and endpoints.

| Feature | Command or option | Behavior |
| --- | --- | --- |
| Discover commands | `--help`, `-h`, `help <command>`, `<command> --help` | Command-specific usage and examples. Use `--no-color` or `NO_COLOR` for plain output. |
| [Work with blobs](command-line.md) | `blob list`, `upload`, `download`, `show`, `copy`, `rename`, `delete`, `restore` | Local or remote server. Whole folders, pipes and encrypted containers. Interrupted transfers leave no partial file or blob. |
| [Work with containers](command-line.md#containers) | `container list`, `create`, `show`, `grant`, `delete` | Create and share containers. Deleting one that is not empty needs `--recursive`. |
| Inspect versions | `--version`, `version` | Displays daemon, server and engine versions. |
| Configure a host | `init`, `run`, `--data`, `--config` | Flags override `ZTBLOBD_*` environment settings, then JSON. Restart for configuration changes. See the [editor schema](../schemas/ztblobd.schema.json). |
| Install a system service | `install`, `--dry-run`, `--non-interactive` | Wizard or unattended setup with a preview, port and path checks, service account and executable location options. |
| Adopt existing data | `install --data`, `--grant-data-access`, `--take-system-ownership` (Linux) | Reuse existing settings and accounts. Review [directory and file ownership](ztblobd.md#reuse-existing-data) before granting access. |
| Discover and inspect | `instances`, `status` | Inspect paths, versions, endpoints, startup modes and process state. |
| Manage lifecycle | `start`, `stop`, `restart` | Start, drain and stop, or restart with current configuration. |
| Control boot and manual startup | `autostart on`, `autostart off`, `--no-start`, `--no-autostart` | Choose initial behavior at install. Later boot preference changes leave the running process alone. |
| Block or allow starts | `disable`, `enable` | Disabling stops the instance and blocks starts. Enabling restores eligibility and preserves the boot preference. |
| Read the log | `logs`, `logs --follow` | Show the last 50 entries or follow live output, from the journal or the Windows Application log. |
| Upgrade an instance | `upgrade`, `upgrade --dry-run` | Replace the installed executable. Check readiness for a running service and attempt executable rollback on failure. A stopped service stays stopped. |
| Remove an instance | `uninstall`, `uninstall --purge` | Default removal keeps data. Purge requires interactive path confirmation and erases the root, including local backups. |
| Run a per-user service | `--user-service` | Linux only. Supports install, start, stop, restart, status and uninstall. Uses the original executable path. |
| Activate through systemd sockets | [Service and socket templates](ztblobd.md#user-services-and-socket-activation) | Linux only. Accept inherited listeners and send readiness and shutdown notifications. Authentication and TLS rules still apply. |

## Packages and releases

| Deliverable | Package or workflow | Purpose |
| --- | --- | --- |
| Shared contracts | `ZoneTree.BlobStorage` | Interfaces, result types, permissions, options, limits and exceptions. |
| Client and host libraries | `ZoneTree.BlobStorage.Client`, `ZoneTree.BlobStorage.Server` | .NET 11 APIs compatible with Native AOT. |
| Native daemon | `ZoneTree.BlobStorage.Server.Daemon` | Tool selector for Linux and Windows on x64 and Arm64. Standalone archives include the executable, schema, service templates and [MIT license](../LICENSE). |
| Local verification | [Verification script](../scripts/verify-packages.sh) | Install from a local NuGet feed, preview installation and exercise a Native AOT application against the packaged daemon. |
| Continuous integration | [Build and test workflow](../.github/workflows/dotnet.yml) | Library, package and native integration checks, including real systemd and Windows services on disposable runners. |
| Publishing | [Release workflow](../.github/workflows/publish-nuget.yml) · [Release guide](releasing.md) | Manual verification or publishing with NuGet trusted publishing, symbol packages, tagged GitHub releases and archive checksums. |

## Scope and exclusions

| Area | Current boundary |
| --- | --- |
| Deployment | Linux and Windows on x64 and Arm64. The project provides no macOS or Docker deployment package. |
| Availability | One owner per storage directory. No cluster membership, replica placement, replication or automatic failover. |
| Protocol | Clients use the ZoneTree blob protocol over TCP or Unix sockets. No S3 or HTTP REST endpoint. |
| Transactions | Multi-key blob operations use internal recovery intents. There is no public cross-store transaction or transactional linking of staged blobs to database rows. |
