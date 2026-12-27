# Operating ztblobd

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Command line](command-line.md) · [Storage](storage.md) · [Backup and restore](backup.md) · [Metrics](metrics.md) · [Publishing](releasing.md)

## Install the command

[Build the daemon from source](../README.md#start-a-server). For a published
version, download the standalone archive for your system from
[Releases](https://github.com/ZoneTree/ZoneTree.BlobStorage/releases)
or install the native tool with the .NET 11 SDK.

```sh
dotnet tool install --global ZoneTree.BlobStorage.Server.Daemon
ztblobd --version
ztblobd --help
ztblobd help install
ztblobd upgrade --help
```

The native executable runs without a shared .NET runtime, and on Linux
without `libicu`.
Use `--no-color` or set `NO_COLOR` for plain output. Usage errors generally
return 2 and operational failures return 1. Status returns zero for a running
instance. To list, upload and download blobs, see the
[command line guide](command-line.md).

The examples in this guide are for Linux. The same commands work on Windows,
and [Windows](#windows) covers what differs there.

## Start in the foreground

```sh
ztblobd init --data ./data --admin admin
ztblobd run --data ./data
```

The default is loopback TCP on port 7800. Starting a second process against
the same storage directory fails. Press Ctrl+C or send SIGTERM to stop it.
Use a different directory and port to run a second independent server.

```sh
ztblobd init --data ./media --port 7801 --unix media.sock
ztblobd run --data ./media
```

The socket path above is relative to the data root. For a socket-only server,
use `--listen unix:/absolute/path`. Repeated `--listen` flags accept IPv4,
bracketed IPv6, `localhost`, `*` and Unix sockets. When you initialize with
`--listen` and only TCP addresses, the daemon adds a local `ztblobd.sock`
if the path fits. Run-time listener overrides replace the saved list.
Port zero lets the kernel choose a port. Use a fixed port or local socket for
a client such as the backup command that reads the configuration from disk.

## Accounts

`init` stores the administrator's SCRAM-SHA-256 verifier and grants in the
shared ZoneTree under `storage/metadata/`. The daemon reads these accounts at
startup. Keep this directory private to the service account (mode 0700).
`ztblobd.json` contains settings only. Blob backups omit login records.

### Online administration

Leave the server running. The CLI connects to the configured Unix socket or
TCP endpoint as `admin` by default. Peer login uses your Linux account. Use `--admin <name>` for another administrator and
`--config <file>` for a different endpoint configuration. These commands
also work with an [embedded server](storage.md#embed-the-server) when the
configuration points to its listener.

```sh
ztblobd user list --data ./data
ztblobd user create writer --data ./data --create-containers
ztblobd user password writer --data ./data
ztblobd user permissions writer --data ./data --administrator=false --create-containers=false --back-up=false
ztblobd user disconnect writer --data ./data
ztblobd user disable writer --data ./data
ztblobd user enable writer --data ./data
ztblobd user delete writer --data ./data
```

`create` rejects duplicate names and defaults to no server grants.
`--back-up` lets a login [pull backups](backup.md#pull-backups-to-your-own-machine)
of the whole server and nothing else.
`permissions` replaces all three grants, so specify all three flags. Server grants take
effect on subsequent requests. Use [container permissions](client.md#permissions-and-quotas)
to control access to specific containers. `disconnect` allows immediate
reconnection. Password changes, disabling and deletion revoke existing
sessions. Deleting a user also removes their explicit container grants.
Keep at least one enabled administrator.

The CLI reads the administrator password from `--admin-password-file`,
`ZTBLOBD_ADMIN_PASSWORD`, or a hidden prompt. For `create` and `password`,
supply the new password separately with `--password-file`,
`ZTBLOBD_USER_PASSWORD`, or the second prompt. Redirected input supplies
one line per missing password in that order. A password can have any
characters and has to be entered exactly as it was set. `²` is not `2`. Use `--user=<name>` in place of a positional name beginning with
a dash.

### Graceful drain

```sh
ztblobd drain --data ./data --timeout 45
```

An administrator can stop the listeners and let active requests, leased
downloads, open piece writers and temporary uploads finish. The daemon
refuses new work during the drain. It closes the remaining connections at
the deadline, reports how many were still busy, then closes storage and
exits. An interrupted write may have committed. Check its result after
reconnecting. Persistent multipart uploads can be resumed after restart.

The default grace period is 30 seconds. Set `DrainTimeoutSeconds`,
`--drain-timeout` or `ZTBLOBD_DRAIN_TIMEOUT` for the server. SIGTERM and
Ctrl+C use that value. The command's `--timeout` overrides it for one drain.
Zero ends the grace period immediately. The timeout covers waiting for
transfers. Storage cleanup can take longer. Allow time for both in
systemd's `TimeoutStopSec`. With socket activation, stop the socket unit too
if the server should stay offline.

### Offline recovery

If you lose the administrator password, stop the host and run the offline
command as the owner of the data. Use the existing administrator's name.

```sh
ztblobd user --data ./data --user admin
ztblobd user --data ./data --user reader
ztblobd user --data ./data --user writer --create-containers
ztblobd user --data ./data --user writer --create-containers=false
```

This form creates a regular account or resets an existing password. It
preserves administrator and disabled status. Omitting `--create-containers`
or `--back-up` preserves that grant too. Initialize the first administrator before use.

Local commands accept `--admin-password-file`, then `ZTBLOBD_ADMIN_PASSWORD`,
then one redirected input line or a hidden terminal prompt. The option also
supplies the selected user's new password for offline recovery. The installer uses a password file, the environment or an
interactive prompt. It does not read a password from redirected stdin.

### Password files

A schedule or a script cannot type a password, so it reads one from a file.
This asks for the password and stores it encrypted:

```sh
ztblobd protect-password ~/.config/media-password
```

Use the file for any option or setting that takes a password file.

With systemd 256 or later, as on Ubuntu 26.04, `systemd-creds` encrypts the
password for the account that owns the file, with a key that only root can
read and with the TPM if the machine has one. Elsewhere the key comes from
`/etc/machine-id`, which every program on the machine can read. The command
says which one it used.

| Who has the file | systemd with a TPM | systemd without a TPM | Machine ID |
| --- | --- | --- | --- |
| Someone with a copy, from a synced folder, a repository or a backup of your home directory | Safe | Safe | Safe |
| Other users of this machine, who cannot read the file | Safe | Safe | Safe |
| Someone with the whole disk, unless it is encrypted | Safe | Exposed | Exposed |
| Root, and programs that run as its owner | Exposed | Exposed | Exposed |

The file works only on this machine and, with systemd, for this account. Run
the command again with `--replace` after a move, a reinstallation or a cleared
TPM. Cloned machines can share a machine ID, and a file made with it works on
each of them. A container needs a fixed ID, or a plain password file.

A plain file with the password on one line works too. `ztblobd` refuses a
password file that other users can read, so set its mode to 0600. It accepts any
mode below `/run`, where Docker and systemd put secrets.

To encrypt a plain file, pass it as redirected input:

```sh
ztblobd protect-password --replace media-password < media-password
```

A system service needs a file for its own account. Name the service with
`--for`, and the command offers to continue with `sudo`:

```sh
ztblobd protect-password --for media /var/lib/ztblobd/media/backup-password
```

The file can be in any folder that the service can reach. The service's data
root always works, whoever owns it. Home and temporary folders outside the data
root are hidden from the service, so the command refuses them.

## Install a system service

This is for Linux. For Windows, see [Windows service](#windows-service).

The native installer creates a systemd unit, copies the executable, and
initializes a new data root under the service account. Run a preview without
root first. The interactive wizard shows the plan before applying it.

```sh
ztblobd install --name media --dry-run --non-interactive
sudo "$(command -v ztblobd)" install --name media --listen 127.0.0.1:7801
ztblobd instances
ztblobd status --name media
ztblobd logs --name media --follow
```

Omit `--name` for `default`. The installer suggests an available loopback
port starting at 7800. It checks listeners and data paths against installed
instances. Names are case-insensitive. Use letters, digits, underscores,
hyphens and dots, starting with a letter or digit.

| Setting | Default for the media instance |
| --- | --- |
| Unit | `ztblobd-media.service` in `/etc/systemd/system` |
| Executable | `/usr/local/lib/ztblobd/media/ztblobd` |
| Data | `/var/lib/ztblobd/media` |
| Linux account | `ztblobd` |
| Start now and on boot | Both enabled |

Specify `--bin-dir`, `--data` and `--service-user` to change those defaults.
Use an absolute, root-owned executable path outside the data directory.
The installer refuses symlinked data paths and edited or unrecognized units.
Use distinct service accounts for instances that need filesystem isolation.

For unattended setup on a new root, supply an administrator password file.
The following example leaves the service stopped and starts it only on demand.

```sh
sudo "$(command -v ztblobd)" install --name reports --non-interactive \
  --admin admin --admin-password-file /run/secrets/ztblobd \
  --listen 127.0.0.1:7802 --no-start --no-autostart
sudo "$(command -v ztblobd)" start --name reports
```

### Reuse existing data

Back up the data and stop the running server. Choose a service account with
access to the storage tree. Pass `--data` and omit administrator, TLS and
listener options. The installer keeps existing logins and configuration.

- `--grant-data-access` permits a group change and group read, write and
  traversal on the root directory. It leaves storage files unchanged.
- `--take-system-ownership` permits transfer of `ztblobd.json` and
  `.ztblobd.lock` to the service account with private permissions. It leaves
  the storage tree untouched, including the shared metadata directory.
- Use `--dry-run` to inspect proposed changes first. Existing blob files
  must already be readable and writable by the selected account.

### Control a named instance

Run service changes with `sudo "$(command -v ztblobd)"` followed by the
command and `--name media`. For read operations use `ztblobd` directly
when your account can read the service metadata and journal.

| Command | Effect |
| --- | --- |
| `instances` | List all managed instances, PIDs, startup modes, versions, endpoints and paths. |
| `status` | Inspect the selected instance and compare its version to the tool. |
| `logs`, `logs --follow` | Show the last 50 journal entries or follow new entries. |
| `start`, `stop`, `restart` | Start, shut down, or reopen with current settings. |
| `autostart on`, `autostart off` | Change boot behavior without interrupting the current process. |
| `disable` | Stop a running service and block subsequent starts, retaining the boot preference. |
| `enable` | Remove the block. Use `start` when you want the server running again. |
| `upgrade` | Replace the installed executable with the invoking release. |
| `uninstall` | Remove the service and its installed executable. Keep the account, configuration, blobs and backups. |

`uninstall --purge` permanently erases the selected data root, including
local backups. It requires a terminal and exact directory confirmation.
The installer refuses mounted data and checks deletion permissions before stopping.

### Upgrade

First [back up](backup.md) each instance, preferably to another disk or machine. Update the command or unpack the new archive to a separate path.
Each system service keeps its own executable until you upgrade that instance.

```sh
dotnet tool update --global ZoneTree.BlobStorage.Server.Daemon
ztblobd --version
ztblobd instances
ztblobd upgrade --name media --dry-run
sudo "$(command -v ztblobd)" upgrade --name media
ztblobd status --name media
```

The upgrade stages the new executable in the installation directory. For an
active server it stops the service, replaces the binary and waits for readiness.
On startup failure it attempts to restore the previous executable and restart
it. A stopped service stays stopped. Rollback covers the executable only.
Keep a backup for data recovery. Use `--non-interactive` for unattended upgrades.

### User services and socket activation

For a per-user service, initialize a directory first, then use
`ztblobd install --user-service --data ./data --name local`.
Use `--user-service` on `start`, `stop`, `restart`, `status` and `uninstall`
for that registration. The unit references the executable path used at
installation. Keep that path available or reinstall the unit after moving
the executable. System-wide upgrade, instance discovery and startup controls
apply to managed system units.

For socket activation, use the manual [service](../tools/ZoneTree.BlobStorage.Server.Daemon/deploy/ztblobd.service)
and [socket](../tools/ZoneTree.BlobStorage.Server.Daemon/deploy/ztblobd.socket)
templates. Follow the setup comments in the service file. When systemd passes
listening descriptors, they replace the configured listeners. Authentication
and TCP certificate requirements still apply. The daemon reports readiness
and shutdown through the systemd notification socket.

## Windows

`ztblobd` runs on Windows x64 and Arm64 with the same commands, configuration
and storage format. Backups can be restored on the other system. Run
`ztblobd <command> --help` there for examples with Windows paths.

These need Linux: socket activation, `--user-service` and `--unix-peer-logins`.

### Windows service

Preview an installation first. Then open PowerShell as Administrator to install
it. The wizard shows the plan before it changes anything.

```powershell
ztblobd install --name media --dry-run --non-interactive
ztblobd install --name media --listen 127.0.0.1:7801
ztblobd status --name media
ztblobd logs --name media --follow
```

| Setting | Default for the media instance |
| --- | --- |
| Service | `ztblobd-media` |
| Executable | `C:\Program Files\ZoneTree.BlobStorage\media\ztblobd.exe` |
| Data | `C:\ProgramData\ZoneTree.BlobStorage\media` |
| Account | `NT SERVICE\ztblobd-media`, which Windows manages and which has no password |
| Start now and on boot | Both enabled |

Only the service, administrators and SYSTEM can open the data directory. The
directories for the executable and the data must be on a local drive, in a place
that only administrators can replace. Existing data needs `--grant-data-access`,
which replaces the permissions of the directory and its contents.

To run the service as another account, pass `--service-user`. A local or domain
user needs the **Log on as a service** right and a password, from
`--service-password-file`, `ZTBLOBD_SERVICE_PASSWORD` or the prompt.

The commands to [control](#control-a-named-instance) and [upgrade](#upgrade) an
instance are the same, in a PowerShell window of an administrator instead of
with `sudo`. `logs` shows the entries of the service in the Windows Application
log. Run `uninstall` from the .NET tool or a separate copy of `ztblobd.exe`, not
from the installed one.

### Password files on Windows

`ztblobd protect-password` encrypts the password with Windows, for your account
on this machine. With `--for`, it encrypts it for the machine, and only the
service and administrators can read the file.

```powershell
ztblobd protect-password media-password
ztblobd protect-password --for media C:\ProgramData\ZoneTree.BlobStorage\media\backup-password
```

A plain file works too. `ztblobd` refuses one that every user of the machine can
read, and shows the `icacls` command that closes it.

### Other directories

A service can use any directory that its account may use. To back up to another
disk, give it that directory:

```powershell
icacls D:\backups\media /grant "NT SERVICE\ztblobd-media:(OI)(CI)M"
```

In `ztblobd.json`, write a backslash twice, as in `"D:\\backups\\media"`, or use
`/` instead.

## Configuration

`run --data ./data` reads `./data/ztblobd.json`. Use `--config` or
`ZTBLOBD_CONFIG` for another file. The data root defaults to its directory
unless supplied through `--data` or `ZTBLOBD_DATA_ROOT`. The command
`run` is optional when invoking the daemon with these flags. Flags take
precedence over environment variables and then JSON. Changes take effect
on restart. The server rejects unknown JSON properties. `run` checks all
settings and the files they name before it opens the data, and lists every
problem it finds, one on each line.
New configurations reference the [editor schema](../schemas/ztblobd.schema.json).
The daemon never fetches it. For offline editing, set `$schema` to the file
from the standalone archive.

```json
{
  "Listen": ["127.0.0.1:7800", "unix:ztblobd.sock"],
  "MaxConnections": 1024,
  "MaxConcurrentHandlers": 256,
  "MaxUploadsPerConnection": 128,
  "Storage": {
    "Synchronous": "normal",
    "VolumeSize": 1073741824,
    "InlineSize": 4096,
    "CompactionThreshold": 0.5,
    "CompactionInterval": "00:01:00",
    "DownloadLease": "00:01:00",
    "StageLifetime": "1.00:00:00",
    "StageSweepInterval": "01:00:00"
  }
}
```

`Listen` takes precedence over `Address`, `Port` and `UnixSocket`.
Relative certificate, token and socket paths resolve under the data root.
For settings such as `--storage-volume-size`, uppercase the name, replace
hyphens with underscores and prepend `ZTBLOBD_`. For example,
`ZTBLOBD_STORAGE_VOLUME_SIZE=512MiB` sets the target size. A comma-separated
`ZTBLOBD_LISTEN` sets multiple endpoints. Run `ztblobd run --help` for limits.

### Connection limits

`MaxConnections` limits each listener to 1,024 connections by default.
`MaxConcurrentHandlers` controls how many general requests one connection
can run at once. Set it from 1 to 1,024 with `--max-concurrent-handlers`
or `ZTBLOBD_MAX_CONCURRENT_HANDLERS`. The default is 256. The embedded host
uses the same setting on `ZoneTreeBlobServerOptions`.

Each connection has five additional handler pools with up to 16 concurrent
requests each. Two handle ordinary and streamed piece writes. The others
handle append commits, piece aborts and control operations such as download
lease renewal, release and metadata status. This lets a client keep a download alive or
finish an append while general requests are waiting. WAL sync, backups and
compaction use general handlers.

For upload bodies from 80 KiB through 4 MiB, the server checks access and
pulls the bytes over the same connection into pooled buffers.
Up to 64 general requests per connection can hold such a buffer. Streamed
piece writers have their own 16 slots so waiting appends cannot consume
all the buffers needed to finish an existing write.

`MaxUploadsPerConnection` separately limits active piece writers and temporary
uploads to 128 each by default. These limits do not allocate a thread per
handler or reserve the memory for every possible upload.

### ZoneTree settings

The [metadata engine settings](storage.md#metadata-engine-settings) apply to
the entire server. Put overrides under `Storage` in `ztblobd.json`. For example,
to increase the key cache and checkpoint every half hour, merge these fields
into the existing configuration and restart the server.

```json
{
  "Storage": {
    "DiskSegmentOptions": { "KeyCacheSize": 4096 },
    "MaintainerOptions": { "PeriodicCompactionInterval": "00:30:00" },
    "WriteAheadLogOptions": { "MaximumChunkSize": "64MiB" }
  }
}
```

Every leaf setting also has a command-line flag and an environment variable,
such as `--storage-disk-segment-options-key-cache-size 4096` and
`ZTBLOBD_STORAGE_DISK_SEGMENT_OPTIONS_KEY_CACHE_SIZE=4096`. Flags take precedence
over environment variables, then file settings. `init` and `restore` save their
settings. Overrides on `run` last for that process.

### Write durability

The default `normal` policy syncs the shared WAL in the background. Recent
writes can be lost on power failure. Set `Storage.Synchronous` to `"full"`,
pass `--storage-synchronous full`, or set `ZTBLOBD_STORAGE_SYNCHRONOUS=full`
to wait for a disk sync on each blob write.

To sync all completed writes on a running server, use any authenticated
login. Supply the login with `--admin` (defaults to `admin`).

```sh
ztblobd sync-wal --data "$HOME/ztblob"
```

This command uses the same [durability guarantee](storage.md#write-durability)
as `SyncWalAsync()` and leaves the current metadata segment open.

### Storage maintenance

Use an administrator login against a running server. These commands apply
to all containers. `compact` reclaims fragmented volumes, then checkpoints
and merges the shared ZoneTree metadata.

```sh
ztblobd maintenance status --data "$HOME/ztblob"
ztblobd checkpoint --wait --data "$HOME/ztblob"
ztblobd compact --data "$HOME/ztblob"
```

To limit the work, use either `compact --metadata-only` or
`compact --volumes-only`. Manual volume compaction ignores the automatic
threshold and skips volumes with pending writes. Retired files remain until
a later pass can remove them after the lease grace period and any active
readers or backups finish.

Omit `--wait` to return as soon as the checkpoint starts. Use
`ztblobd maintenance --help` for merge, wait and cancellation commands.
See the [full command and API comparison](storage.md#storage-maintenance).

### Backups

Add a `Backup` section to back up to a directory or to another `ztblobd` at an
interval. [Backup and restore](backup.md) covers the setup, the settings and
the commands.

```json
{
  "Backup": { "Directory": "/mnt/backup/media", "Interval": "01:00:00", "KeepLast": 24, "KeepDaily": 7 }
}
```

A `Pull` section backs up other servers to directories on this machine. To do
that once, without a server here, use
[`ztblobd backup pull`](backup.md#pull-backups-to-your-own-machine).

### Metrics

Set `MetricsListen` to serve [Prometheus metrics](metrics.md) at `/metrics`.
The endpoint is off by default. Outside loopback it requires TLS and a token.

```sh
ztblobd run --data "$HOME/ztblob" --metrics-listen 127.0.0.1:9780
curl http://127.0.0.1:9780/metrics
```

For an installed instance, add the setting to `ztblobd.json` in its data root
and restart the instance.

### Anonymous access and unencrypted TCP

The daemon normally requires a login and uses TLS outside loopback.
Three settings control access to blob listeners. All default
to `false`. Startup lists each listener's transport and login modes.

| JSON setting | Switch | Effect |
| --- | --- | --- |
| `AllowUnencryptedTcp` | `--allow-unencrypted-tcp` | Permit TCP without TLS on network addresses. Set the same option on the client. |
| `AllowAnonymousAccess` | `--allow-anonymous-access` | Accept [anonymous clients](client.md#anonymous-connections) alongside named logins. |
| `AllowAnonymousContainerCreation` | `--allow-anonymous-container-creation` | Let anonymous clients create containers. Requires anonymous access. |

Use the switches with `init`, `run`, `restore` or a new system service
installation. Environment overrides for the daemon are
`ZTBLOBD_ALLOW_UNENCRYPTED_TCP`, `ZTBLOBD_ALLOW_ANONYMOUS_ACCESS` and
`ZTBLOBD_ALLOW_ANONYMOUS_CONTAINER_CREATION`.

For a home server at `192.168.1.10`, initialize a shared store and start the daemon.

```sh
ztblobd init --data ./home --listen 192.168.1.10:7800 \
  --allow-unencrypted-tcp --allow-anonymous-access --allow-anonymous-container-creation
ztblobd run --data ./home
```

Initialization still sets up a named administrator. Anonymous connections
use only the `Everyone` grants of each container, including existing grants.
Check those grants before enabling access. `Write` includes overwriting and
deleting blobs. `Administer` includes changing permissions and deleting the
container. Anonymous creation defaults to `Read | Write` for everyone.
Server administration and explicit WAL sync still require a login.

Anyone who can reach the listener can request anonymous access. Plain TCP
carries blob data and metadata in cleartext. Use it only on a trusted network
or inside an encrypted tunnel, and restrict who can reach the port.
To keep encryption, omit `AllowUnencryptedTcp` and configure a server
certificate. Mandatory client certificates are incompatible with anonymous
access. Unix sockets with `UnixPeerLogins` always require a matching account.
[Metrics](metrics.md) retain their separate TLS and token requirements.

### TLS

TCP outside loopback requires TLS by default. For PEM files set `Certificate` and
`PrivateKey` in the configuration, or pass `--tls-certificate` and
`--tls-key`. Use absolute PEM paths during service installation and grant
read access to the service account. For PKCS#12 use `TlsPfx` or
`--tls-pfx` with `ZTBLOBD_TLS_PASSWORD` if needed. Keep passwords outside
the configuration. Use the certificate's hostname in the client.

### Mutual TLS

For TCP, configure the server certificate above and set
`TlsClientCertificates` and `TlsClientCa` in the same JSON object.

```json
{
  "Listen": ["127.0.0.1:7800"],
  "Certificate": "/etc/ztblobd/server.pem",
  "PrivateKey": "/etc/ztblobd/server.key",
  "TlsClientCertificates": "verify-full",
  "TlsClientCa": "/etc/ztblobd/clients-ca.pem"
}
```

| Mode | Client requirements |
| --- | --- |
| `none` (default) | SCRAM password or explicitly enabled anonymous access. Omit the client CA file. |
| `verify-ca` | Password and a valid client certificate issued by a CA in the PEM bundle. |
| `verify-full` | The certificate must also name the user. Password accounts still require SCRAM. |

The server checks DNS subject alternative names for an exact, case-sensitive
match. It checks the common name only when there are no DNS names. Only
the configured client authorities are trusted. Revocation lists are not
checked. Use short-lived certificates and disable compromised accounts.

Use `--tls-client-certificates` and `--tls-client-ca` with `init`, `run`,
`restore` or a new `install`. For online commands, the client uses the
first configured TCP address when you supply certificate files. The
server certificate must cover that address.

```sh
ztblobd user create ingest --data ./data --certificate-only \
  --tls-client-certificate admin.pem --tls-client-key admin.key \
  --tls-root-certificate server-ca.pem
```

The example authenticates the existing administrator with a password
and certificate. To sign in as a certificate-only user, also pass
`--certificate-login` and select that account with `--admin`. A certificate-only
account can log in only over `verify-full` TCP. Setting a password converts
it to a password account. Keep a working administrator when changing modes.

The three client file options also accept `ZTBLOBD_TLS_CLIENT_CERTIFICATE`,
`ZTBLOBD_TLS_CLIENT_KEY` and `ZTBLOBD_TLS_ROOT_CERTIFICATE`. The client key
can be in the certificate PEM. Omit the server CA option for system trust.

### Linux peer login

Set `UnixPeerLogins` to true or pass `--unix-peer-logins` to require the
kernel-reported Unix socket UID to resolve to the requested account name.
The account must exist and be enabled. For password accounts, a matching
peer can omit the password. Supplying a correct password cannot override
a different Linux user name. This setting also applies to inherited Unix
sockets. TCP keeps its own authentication policy.

Online commands prefer a configured Unix socket and use your Linux user
name in peer mode. Pass `--tcp` to use the first TCP listener instead.
Before enabling peer login on a Unix-only host, grant administrator access
to a matching Linux account with access to the socket.

### Troubleshooting

- If the listener is busy, inspect `ztblobd instances` and `ss -ltn`, or
  `netstat -ano` on Windows.
- For missing permissions, check the Linux account, every parent directory,
  the private files and the journal. Run offline recovery as that service user.
- When a service fails to start after configuration changes, check
  `ztblobd logs --name media` and compare the file with the example above.
- When an installation shows an older version, run the updated tool's
  `upgrade` for that name. Changing the global tool leaves system units pinned.
