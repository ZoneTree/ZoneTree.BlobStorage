# ZoneTree.BlobStorage

A single Linux daemon serves blobs from one local data directory. The daemon
and client target .NET 11 and support Native AOT. The server owns the directory
exclusively and needs no cluster membership, placement service or replication.

The storage engine and transfer code come from ZoneTree.Distributed. They retain
streaming and resumable multipart uploads, range downloads, checksums, conditional
writes, append blobs, server-side copy and rename, metadata, versions, quotas,
permissions, listing and compaction. Staged blobs have expiring references.
Cluster transactions and transactional links are outside the standalone API.

## Run on Linux x64

Install the latest stable .NET 11 SDK, Clang and the zlib development headers.
Run these commands from the repository root.

```sh
dotnet publish tools/ZoneTree.BlobStorage.Server.Daemon -c Release -r linux-x64 -o artifacts/daemon
./artifacts/daemon/ztblobd init --data "$HOME/ztblob" --admin admin
./artifacts/daemon/ztblobd run --data "$HOME/ztblob"
```

Initialization prompts for the administrator password. In scripts the CLI reads
one password line from standard input. The default listener is `127.0.0.1:7800`.
Use Ctrl+C or SIGTERM to stop the daemon.

## Connect from .NET

Reference [ZoneTree.BlobStorage.Client](src/ZoneTree.BlobStorage.Client/ZoneTree.BlobStorage.Client.csproj)
from a .NET 11 application. Supply the password through your secret provider.
This example reads it from the environment.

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

Reuse the client across concurrent calls and dispose downloads when done.
The [storage interfaces](src/ZoneTree.BlobStorage/IBlobStorage.cs) describe
permissions, conditions and transfer options. The
[native integration test](tests/ZoneTree.BlobStorage.NativeTests/EndToEnd.cs)
shows how to embed a server and resume a multipart upload after a restart.

## Configuration and accounts

The data root contains `ztblobd.json`, `users.json` and `storage/`. The daemon
stores SCRAM-SHA-256 login verifiers in a private file. Protect this directory
and its backups. With the daemon stopped, create a user or reset a password.

```sh
./artifacts/daemon/ztblobd user --data "$HOME/ztblob" --user writer --create-containers
```

New containers are private to their creator by default. Administrators have
server-wide access. Use `SetContainerPermissionsAsync` to grant individual
users read, write or administration rights on a container.

Edit `ztblobd.json` while the server is stopped. Relative paths resolve under
the data root.

- `Address` is a numeric IP address. Set it to `null` for Unix sockets only.
- Set `UnixSocket` to a socket path or pass `--unix blob.sock` at initialization.
  Set the client's `UnixSocket` to the corresponding absolute path.
- TCP outside loopback requires a PEM `Certificate` and its `PrivateKey`.
  Clients validate the server certificate against `Host`. They enable TLS
  automatically for remote hosts. Set `UseTls = true` for TLS on loopback.
- `Storage` controls volume and inline sizes, compaction, download leases
  and stage expiration. See [BlobStorageOptions](src/ZoneTree.BlobStorage.Server/BlobStorageOptions.cs).

## Back up and restore

Run a backup against a running server as an administrator. The command prints
the completed backup directory. Copy it to separate storage for disaster recovery.

```sh
./artifacts/daemon/ztblobd backup --data "$HOME/ztblob" --name daily
./artifacts/daemon/ztblobd restore --from "$HOME/ztblob/storage/backups/daily" \
    --data "$HOME/ztblob-restored" --admin admin --port 7801
./artifacts/daemon/ztblobd run --data "$HOME/ztblob-restored"
```

Each included container has its own live snapshot. For a consistent point in
time across containers, pause writes during backup. Excluded containers restore
empty. Restore requires a new storage directory and initializes a fresh
administrator. Container permissions keep their principal names. Recreate
additional logins and configure the new listener before exposing it.

## systemd

Place the published executable at a permanent path before installing a user
service. Run the following as the account that owns the data.

```sh
ztblobd install --name local --data "$HOME/ztblob"
ztblobd start --name local
ztblobd status --name local
```

Use `stop` to stop the service and `uninstall` to disable and remove its unit.
The [system service template](tools/ZoneTree.BlobStorage.Server.Daemon/deploy/ztblobd.service)
uses a dedicated `ztblobd` account and `/var/lib/ztblobd`.

## Verify

```sh
dotnet build -c Release -warnaserror
dotnet test tests/ZoneTree.BlobStorage.Tests -c Release --no-build
dotnet publish tests/ZoneTree.BlobStorage.NativeTests -c Release -r linux-x64 -o artifacts/native
./artifacts/native/ZoneTree.BlobStorage.NativeTests ./artifacts/daemon/ztblobd
```

The last command exercises the published daemon from the quick start.
[Directory.Packages.props](Directory.Packages.props) pins stable dependencies.
CI checks for updates with `dotnet package list --outdated --include-transitive`.

## License

[MIT](LICENSE)
