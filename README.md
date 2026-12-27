# ZoneTree.BlobStorage

A single-server blob store for Linux. Run the Native AOT daemon **`ztblobd`**
or host the same storage engine in a .NET 11 application. One process owns the
data directory. Clients connect over TCP or a Unix socket.

[Feature matrix](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/feature-matrix.md) ·
[Client guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/client.md) ·
[Daemon and systemd](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md) ·
[Command line](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/command-line.md) ·
[Storage and recovery](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/storage.md) ·
[Backup and restore](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/backup.md) ·
[Client encryption](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/encryption.md) ·
[Metrics](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/metrics.md) ·
[Benchmarks](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/benchmarks.md) ·
[Build and release](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/releasing.md)

## Features

| What you can do | How it works |
| --- | --- |
| Store files and media | Upload streams or memory, attach content types and metadata, and download byte ranges. |
| [Work from the command line](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/command-line.md) | List, upload, download, copy, rename, delete and restore blobs with `ztblobd`, on this machine or a remote server. Whole folders and pipes work too. |
| Resume large transfers | Upload numbered parts concurrently. Resume by ID from another client or after a restart. |
| Prevent lost updates | Use version tags, create-only writes, or an expected append offset. An open download keeps reading its original version. |
| Maintain logs | Append to a blob and read a consistent snapshot while writers continue. |
| Organize objects | Browse prefixes with delimiters and continuation tokens. Rename within a container or copy across containers on the same server. |
| Recover previous content | Enable versioning per container. List history, read or restore older versions, and set rules that delete old ones. |
| Handle temporary data | Stage unnamed blobs, share references with authorized clients, and expire them automatically. |
| Control access and usage | SCRAM-SHA-256 logins, [mutual TLS](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#mutual-tls), Linux peer logins, [optional anonymous access](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#anonymous-access-and-unencrypted-tcp), per-container grants, byte and object quotas, and usage statistics. |
| [Encrypt in your application](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/encryption.md) | Encrypt contents, content types, metadata and optionally names before they leave your application. The server and its backups never have the key. Ranges, resumable uploads and copies still work. |
| [Drain the server](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#graceful-drain) | Stop accepting work and allow active transfers to finish within a configurable grace period. |
| Manage accounts online | Create, list, disable and delete logins, rotate passwords, change server grants and disconnect sessions from the CLI, client or embedded host. |
| Control durability | Sync the shared write-ahead log after a batch, or enable automatic sync on every blob write. |
| Maintain metadata | Configure ZoneTree disk segments, caches and automatic checkpoints. Inspect and control merges from the CLI, client or embedded host. |
| Reclaim space | Inline small objects, verify checksums on reads, and compact volumes automatically or [on demand](docs/storage.md#storage-maintenance) while readers hold leases. |
| Operate a server | Named systemd services, installation previews, startup controls, logs, socket activation and executable upgrades with rollback. |
| [Monitor a server](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/metrics.md) | Scrape Prometheus metrics from the daemon, or collect the same metrics from an embedded host through OpenTelemetry. |
| [Back up on a schedule](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/backup.md) | Send only what changed to another disk or another `ztblobd` while clients work, with retention rules, checks and a speed limit. Restore from the backups alone. Or pull backups to your own machine with one command. |

The storage and transfer code comes from ZoneTree.Distributed. Each server
uses one raw ZoneTree with a shared write-ahead log for every container,
the catalog and persisted logins. Large payloads live in per-container volumes.
There is no cluster membership, replication,
distributed transaction coordinator or automatic failover. The client uses
the ZoneTree blob protocol.

## Choose a package

| NuGet package | Use it for |
| --- | --- |
| `ZoneTree.BlobStorage.Server.Daemon` | Install the `ztblobd` .NET tool. It selects a Linux x64 or Arm64 native executable. |
| `ZoneTree.BlobStorage.Client` | Connect an application to an existing server. |
| `ZoneTree.BlobStorage.Server` | Host the server inside your process. |
| `ZoneTree.BlobStorage` | Share interfaces, options, exceptions and result types. The client and server include this dependency. |

## Start a server

From source, use the .NET 11 SDK and Clang.
On a Linux x64 host, run the following from the repository root.
Use `linux-arm64` on Arm64.

```sh
dotnet publish tools/ZoneTree.BlobStorage.Server.Daemon -c Release -r linux-x64 -o artifacts/daemon
export PATH="$PWD/artifacts/daemon:$PATH"
```

For a published release, install the native tool with
`dotnet tool install --global ZoneTree.BlobStorage.Server.Daemon`
or download a standalone archive from [Releases](https://github.com/ZoneTree/ZoneTree.BlobStorage/releases).

```sh
ztblobd init --data "$HOME/ztblob" --admin admin
ztblobd run --data "$HOME/ztblob"
```

Initialization prompts for a password. The default listener is
`127.0.0.1:7800`. Use Ctrl+C or SIGTERM to stop the daemon.

With the server running, manage [accounts](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#accounts)
from another terminal. The CLI prompts for the administrator password and,
when creating an account, the new user's password.

```sh
ztblobd user create reader --data "$HOME/ztblob"
ztblobd user list --data "$HOME/ztblob"
```

To [embed the server](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/storage.md#embed-the-server)
with the same accounts and blobs, stop the daemon, set `DataDirectory` to
the `storage` subdirectory of its data root and omit `Users`.

## Try it from the command line

```sh
ztblobd container create files --versioning
echo "Hello, ZoneTree!" > hello.txt
ztblobd blob upload hello.txt files/notes/
ztblobd blob list files/notes/
ztblobd blob download files/notes/hello.txt -
```

Each command asks for the password. See the [command line guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/command-line.md)
for folders, pipes, remote servers and scripts.

## Store and read a blob

Reference `src/ZoneTree.BlobStorage.Client/ZoneTree.BlobStorage.Client.csproj`
or install the released package with `dotnet add package ZoneTree.BlobStorage.Client`.
Set `ZTBLOB_PASSWORD` in the application environment to the password from initialization.

```csharp
using ZoneTree.BlobStorage.Client;

await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
{
    UserName = "admin",
    Password = Environment.GetEnvironmentVariable("ZTBLOB_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTBLOB_PASSWORD.")
});

var files = await client.GetOrCreateContainerAsync("files", new() { Versioning = true });
await files.UploadAsync("notes/hello.txt", "Hello, ZoneTree!"u8.ToArray());
await using var download = await files.DownloadAsync("notes/hello.txt");
await download.Content.CopyToAsync(Console.OpenStandardOutput());
```

The default `Normal` mode allows recent writes to be lost on power failure.
Call `await client.SyncWalAsync();` after a batch, or set `Storage.Synchronous`
to `"full"` to wait for disk sync on every write.

See the [client examples](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/client.md)
for resumable uploads, ranges, append, version recovery, permissions and quotas.

## Manage a Linux service

The wizard installs a separate executable and data directory for each instance.
Preview the plan before applying it.

```sh
ztblobd install --name media --dry-run --non-interactive
sudo "$(command -v ztblobd)" install --name media
ztblobd instances
ztblobd status --name media
ztblobd logs --name media --follow
```

Run `ztblobd --help` for all commands and `ztblobd upgrade --help` for
upgrade behavior. The [operator guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md)
covers upgrades, existing installations and unattended setup.

## Measure performance

Run `./scripts/benchmark.sh` to publish the Native AOT Release daemon and
client, start an isolated server and measure uploads, downloads, metadata
operations and appends. Use `--workload raw` for sequential file writes on
the same filesystem. Each run records current and peak resident memory for
both processes in a CSV under `artifacts/benchmarks/`.
See the [measured throughput, latency and rerun commands](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/benchmarks.md)
or use `./scripts/benchmark.sh --help` to select a workload.

## License

[MIT](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/LICENSE)
