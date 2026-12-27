![ZoneTree.BlobStorage — High-performance object storage for .NET](https://raw.githubusercontent.com/ZoneTree/ZoneTree.BlobStorage/main/docs/images/banner.png)

# ZoneTree.BlobStorage

[![NuGet Server](https://img.shields.io/nuget/v/ZoneTree.BlobStorage.Server.svg?label=ZoneTree.BlobStorage.Server)](https://www.nuget.org/packages/ZoneTree.BlobStorage.Server/)
[![NuGet Client](https://img.shields.io/nuget/v/ZoneTree.BlobStorage.Client.svg?label=ZoneTree.BlobStorage.Client)](https://www.nuget.org/packages/ZoneTree.BlobStorage.Client/)
[![Build and test](https://github.com/ZoneTree/ZoneTree.BlobStorage/actions/workflows/dotnet.yml/badge.svg)](https://github.com/ZoneTree/ZoneTree.BlobStorage/actions/workflows/dotnet.yml)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/LICENSE)
![.NET](https://img.shields.io/badge/.NET-11-512BD4.svg)
![Linux](https://img.shields.io/badge/Linux-x64%20%7C%20Arm64-334155.svg)
![Windows](https://img.shields.io/badge/Windows-x64%20%7C%20Arm64-334155.svg)
[![Join Discord](https://img.shields.io/badge/Discord-Join-5865F2?logo=discord&logoColor=white)](https://discord.gg/d9aDtzVNNv)

**ZoneTree.BlobStorage is a high-performance object store for .NET with resumable uploads,
version history and client-side encryption.**

An editor can replace a video while someone is downloading it. The open download
finishes with the original cut. New downloads get the replacement. With versioning
enabled, you can bring back the original without uploading it again.

Run `ztblobd` as a native executable on Linux or Windows, or [host the server in your .NET 11 application](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/storage.md#embed-the-server).
The same executable doubles as a command-line client. From C#, share one connection
across concurrent transfers over TCP or a Unix domain socket.

[Quick start](#quick-start) · [.NET client](#net-client-example) · [Command line](#files-and-pipes) · [Performance](#performance) · [Backups](#backup-and-restore) · [Feature matrix](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/feature-matrix.md)

![With 16 workers on one connection, batch calls transferred 623,183 uploads and 2,227,928 downloads per second for 1 KiB blobs. Individual 4 MiB transfers reached 3,766 MiB/s uploading and 4,535 MiB/s downloading.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.BlobStorage/main/docs/images/readme-overview.svg)

In the [500,000-blob test](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/benchmarks.md#longer-run-for-inline-blobs),
`DownloadManyAsync` read **2.23 million 1 KiB blobs per second**. Individual downloads
of the same size reached **208,000 blobs per second**. The client and server ran
on one Linux host over loopback TCP without TLS. Downloads used warm caches.
Upload rates exclude the separately timed final disk sync.

## Quick start

Use two terminals. The first runs the server. The second uses the same
`ztblobd` executable to store a file and read it back.

### Start a server

Build the Native AOT daemon with the .NET 11 SDK and Clang. Use `linux-arm64`
in place of `linux-x64` on Arm64. On Windows, use `win-x64` or `win-arm64`, and the
C++ build tools of Visual Studio instead of Clang.

```sh
git clone https://github.com/ZoneTree/ZoneTree.BlobStorage.git
cd ZoneTree.BlobStorage
dotnet publish tools/ZoneTree.BlobStorage.Server.Daemon -c Release -r linux-x64 -o artifacts/daemon
export PATH="$PWD/artifacts/daemon:$PATH"
```

For a published version, [download the standalone executable](https://github.com/ZoneTree/ZoneTree.BlobStorage/releases)
or install it with `dotnet tool install --global ZoneTree.BlobStorage.Server.Daemon`.
The native executable runs without a shared .NET runtime.

Initialize the data directory once. Choose an administrator password when prompted,
then leave the server running on `127.0.0.1:7800`.

```sh
ztblobd init --data "$HOME/ztblob" --admin admin
ztblobd run --data "$HOME/ztblob"
```

Press Ctrl+C to stop the server. Run the second command again to reopen the same store.

### Upload and read a file

In the second terminal, open the repository root and repeat the `export PATH` command.
The CLI signs in as `admin` by default. In Bash, enter the password once for this
session so the upload can read its content from standard input.

```bash
read -rsp 'Admin password: ' ZTBLOBD_PASSWORD
echo
export ZTBLOBD_PASSWORD

ztblobd container create media --versioning
printf 'First cut\n' | ztblobd blob upload - media/films/notes.txt
ztblobd blob list media/films/
ztblobd blob download media/films/notes.txt -
```

The last command prints `First cut`. In `media/films/notes.txt`, the container is
`media` and the blob name is `films/notes.txt`. A dash reads from standard input
or writes to standard output.

## .NET client example

Keep the server running. In the second terminal, create a console app alongside
the repository and reference the client from source.

```sh
dotnet new console -o ../BlobDemo -f net11.0
dotnet add ../BlobDemo reference src/ZoneTree.BlobStorage.Client/ZoneTree.BlobStorage.Client.csproj
cd ../BlobDemo
```

If you use NuGet, replace the `dotnet add` line with
`dotnet add ../BlobDemo package ZoneTree.BlobStorage.Client`.
Replace `Program.cs` with the following code and run `dotnet run`.
It opens a download, replaces the blob, then reads both versions.

```csharp
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;

await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
{
    UserName = "admin",
    Password = Environment.GetEnvironmentVariable("ZTBLOBD_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTBLOBD_PASSWORD.")
});

var media = await client.GetOrCreateContainerAsync("media", new() { Versioning = true });
const string name = "films/title.txt";
var first = await media.UploadAsync(name, "First cut"u8.ToArray());
await using var original = await media.DownloadAsync(name);

await media.UploadAsync(name, "Final cut"u8.ToArray(), new()
{
    Conditions = BlobConditions.IfVersion(first.VersionTag)
});
await client.SyncWalAsync();

await using var latest = await media.DownloadAsync(name);
using var before = new StreamReader(original.Content);
using var after = new StreamReader(latest.Content);
Console.WriteLine(await before.ReadToEndAsync()); // First cut
Console.WriteLine(await after.ReadToEndAsync());  // Final cut
```

`IfVersion` prevents this update from overwriting someone else's edit. An open
download keeps its view even when versioning is off. Versioning also lets you
[retrieve earlier versions](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/client.md#read-and-restore-history)
after closing the stream. See them from the CLI with `ztblobd blob list media/films/title.txt --versions`.

## Files and pipes

Upload a folder or stream an archive directly into a blob. With a local
`photos` directory and the `media` container above, try either of these workflows.

```bash
# Store each photo separately and download the folder.
ztblobd blob upload ./photos media/photos/
ztblobd blob download media/photos/ ./restored-photos

# Store the entire directory as one compressed blob and list its contents.
set -o pipefail
tar czf - ./photos | ztblobd blob upload - media/photos.tar.gz
ztblobd blob download media/photos.tar.gz - | tar tzf -
```

Uploads from standard input need `ZTBLOBD_PASSWORD` or a
[password file](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#password-files).
Check the pipeline exit status. If the producer fails, the server can still store
the bytes it received. Run `unset ZTBLOBD_PASSWORD` when you finish the examples.

The [command line guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/command-line.md)
also shows how to stream dumps from ZoneTree.Sql and PostgreSQL, connect to a
remote server, skip existing files and restore deleted blobs.

## Performance

Choose the API for the size and number of objects you have.

| Workload | API | What happens |
| --- | --- | --- |
| Thumbnails and small records | `UploadManyAsync`, `DownloadManyAsync` | Multiple blobs share a round trip. Results follow input order. Each write succeeds or fails independently. |
| Files and media | `UploadAsync`, `DownloadAsync` | Pass a stream to upload. Request a byte range to seek into a recording or read a file header. |
| Transfers that must survive a restart | `BeginUploadAsync`, `ResumeUploadAsync` | Save the upload ID, send numbered parts concurrently and resume with the missing parts. |
| Logs | `AppendAsync` | Append at an expected offset while readers continue from a consistent view. |

The chart uses the [longer inline run](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/benchmarks.md#longer-run-for-inline-blobs)
for batch calls and the [full suite](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/benchmarks.md#full-suite)
for individual calls. Both ran on a 20-core Intel Core Ultra 7 265KF with a Samsung
9100 PRO NVMe drive. For 4 MiB blobs, uploads reached **3,729 MiB/s including
the final sync**. The full suite recorded peak resident memory of 975 MiB for
the client and 2,080 MiB for the daemon.

Run the benchmark from the repository root with 40 GiB free. It publishes
separate Native AOT executables for the client and daemon and creates an isolated store.

```sh
./scripts/benchmark.sh
./scripts/benchmark.sh --workload raw --rounds 3 --sizes-kib 64,1024,4096 --mib 1024
```

The [benchmark report](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/benchmarks.md)
includes latency percentiles, memory usage, raw file writes and the CSVs behind
the chart. To regenerate the chart from the checked-in CSVs, run
`python3 scripts/readme_charts.py`.

## Storage and durability

One process owns the storage directory on one Linux or Windows machine. Clients speak
the ZoneTree blob protocol. All containers share one
[ZoneTree](https://github.com/ZoneTree/ZoneTree) and a write-ahead log
(WAL). By default, blobs up to 4 KiB live in the tree with their metadata.
Larger payloads go into checksummed volumes. Background compaction reclaims
space as readers release old data.

| Durability | What it guarantees |
| --- | --- |
| `normal` (default) | Writes survive a process crash. Power loss can undo recent writes since the last disk sync. |
| `await client.SyncWalAsync()` | Wait for a batch to finish, then sync once. This covers completed writes across all containers. |
| `Storage.Synchronous = "full"` | Wait for disk sync on every blob write. Concurrent writes can share a sync. |

To [embed the server](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/storage.md#embed-the-server)
in a .NET 11 process, reference `ZoneTree.BlobStorage.Server`. Stop the daemon
and use `$HOME/ztblob/storage` (with the full path) as the host's `DataDirectory` to reopen the same blobs,
users and grants. Applications use the same client in either deployment.

## Access and encryption

- **Connections.** Remote TCP connections use TLS by default. Choose SCRAM-SHA-256
  passwords, mutual TLS or Linux peer credentials on a Unix socket. Anonymous
  access and unencrypted remote TCP are separate opt-ins.
- **Containers.** Grant read, write and administration rights independently.
  Set byte and object quotas, expire old blobs and versions, and clean up idle uploads.
- **Client encryption.** Use `container.WithEncryption(key)` in C# or
  `ztblobd blob upload --key-file` from the CLI. The client encrypts contents,
  content types and metadata before upload. A separate option hides names.
  Keep the keys apart from the server and its backups.

[Manage accounts](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#accounts) ·
[Permissions and quotas](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/client.md#permissions-and-quotas) ·
[Encryption and key rotation](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/encryption.md)

## Backup and restore

Take a point-in-time backup while clients keep working. Each backup sends
only the data missing at the destination and can be restored independently.
Schedule backups to another disk or another `ztblobd`, or let a separate
machine pull them. Keep daily and weekly backups with retention rules.

Create and verify a local backup of the server from the quick start.

```sh
ztblobd backup --data "$HOME/ztblob" --name first-backup
ztblobd backup list --data "$HOME/ztblob"
ztblobd backup verify --data "$HOME/ztblob"
```

The default location is on the data disk. Choose a separate disk or machine
to survive disk failure. A [restore](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/backup.md#restore)
creates a new data directory. It preserves container grants, so recreate
the intended logins and configure listeners and TLS before serving clients.

## Run as a service

Preview a named systemd installation, then install and inspect it. Each instance
gets its own executable and data directory. Stop the foreground server first
if the service will use the same port.

```sh
ztblobd install --name media --dry-run --non-interactive
sudo "$(command -v ztblobd)" install --name media
ztblobd instances
ztblobd status --name media
ztblobd logs --name media --follow
```

On Windows, run `ztblobd install` in PowerShell as Administrator to install a
[Windows service](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md#windows-service).

The [daemon guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/ztblobd.md)
covers socket activation, graceful drain, upgrades and rollback. Scrape
[Prometheus metrics](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/metrics.md)
from the daemon or collect them through OpenTelemetry in an embedded host.

## NuGet packages

| Package | Use it to |
| --- | --- |
| [`ZoneTree.BlobStorage.Server.Daemon`](https://www.nuget.org/packages/ZoneTree.BlobStorage.Server.Daemon/) | Install the native `ztblobd` command for Linux or Windows on x64 or Arm64. |
| [`ZoneTree.BlobStorage.Client`](https://www.nuget.org/packages/ZoneTree.BlobStorage.Client/) | Connect to a server from a .NET application. |
| [`ZoneTree.BlobStorage.Server`](https://www.nuget.org/packages/ZoneTree.BlobStorage.Server/) | Host the storage engine and its listeners in your process. |
| [`ZoneTree.BlobStorage`](https://www.nuget.org/packages/ZoneTree.BlobStorage/) | Reference shared interfaces, options and result types. Both libraries include this dependency. |

## Building from source

Use the .NET 11 SDK on Linux or Windows. From the repository root, run the
build and the tests that leave system services alone.

```sh
dotnet build -c Release
dotnet test tests/ZoneTree.BlobStorage.Tests -c Release --no-build --filter 'TestCategory!=Service'
```

See the [release guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/releasing.md)
for Native AOT checks, package verification and the tests with real services.

## Documentation and community

| Guide | Topics |
| --- | --- |
| [Feature matrix](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/feature-matrix.md) | Every feature by client, embedded host and CLI |
| [Client guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/client.md) | Ranges, batches, staging, multipart uploads and version recovery |
| [Command line](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/command-line.md) | Files, folders, pipes and remote connections |
| [Storage and recovery](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/storage.md) | Data layout, durability, checkpoints and manual compaction |
| [Backup guide](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/docs/backup.md) | Schedules, pull backups, verification and restore |

[Issues](https://github.com/ZoneTree/ZoneTree.BlobStorage/issues) · [Discord](https://discord.gg/d9aDtzVNNv) · [ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql) · [ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server)

## License

[MIT](https://github.com/ZoneTree/ZoneTree.BlobStorage/blob/main/LICENSE)
