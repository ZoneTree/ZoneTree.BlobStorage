# Client guide

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Daemon](ztblobd.md) · [Storage](storage.md) · [Backup](backup.md) · [Encryption](encryption.md) · [Metrics](metrics.md)

The [public interfaces](../src/ZoneTree.BlobStorage/IBlobStorage.cs) define
the storage operations. These examples use a new container on a local server.
Run them in order in a .NET 11 console app with implicit usings enabled.

## Connect once

```csharp
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;

await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
{
    Host = "127.0.0.1",
    Port = 7800,
    UserName = "admin",
    Password = Environment.GetEnvironmentVariable("ZTBLOB_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTBLOB_PASSWORD.")
});
var files = await client.GetOrCreateContainerAsync("manual", new() { Versioning = true });
```

Reuse the client for concurrent operations. A container handle belongs to
that connection. After a disconnect, reconnect and reopen the container.
`GetOrCreateContainerAsync` applies options only when creating it. Use
`SetContainerVersioningAsync` to change an existing container.

The server defaults to [256 general handlers per connection](ztblobd.md#connection-limits).
Both ends reserve transport capacity for lease renewals, lease releases,
metadata status and the operations that let an active append finish.
The client has no fixed request deadline. Pass a cancellation token to set one.

Requests and replies allow 128 MiB each, with 4 KiB reserved for headers.
If a listing with long names or content types exceeds the payload limit,
retry with a smaller page. Large blobs use pieces of up to 4 MiB and
streamed extents. Both uploads and downloads allow 120 seconds of inactivity
on an open stream. Each chunk resets the timer, so transfers can run longer.

For Unix sockets, set `UnixSocket` to the absolute path. Remote TCP connections
use TLS by default and validate the certificate against `Host`. Set `UseTls = true` for
a TLS listener on loopback. For [mutual TLS](ztblobd.md#mutual-tls), set
`TlsClientCertificate` to an `X509Certificate2` with its private key.
To trust a private server CA in place of system roots, set `TlsRootCertificate`.
Either option enables TLS and keeps host name validation enabled.

```csharp
using var certificate = X509Certificate2.CreateFromPemFile("ingest.pem", "ingest.key");
using var root = X509Certificate2.CreateFromPem(File.ReadAllText("server-ca.pem"));
await using var ingest = await ZoneTreeBlobClient.ConnectAsync(new()
{
    Host = "localhost", UserName = "ingest",
    TlsClientCertificate = certificate, TlsRootCertificate = root
});
```

This example uses `System.Security.Cryptography.X509Certificates` and a
certificate-only account. For a password account supply `Password` too.
With [Linux peer login](ztblobd.md#linux-peer-login), set `UnixSocket` and
`UserName = Environment.UserName` and omit the password and TLS options.

### Anonymous connections

For the [home server example](ztblobd.md#anonymous-access-and-unencrypted-tcp),
connect without a user name or password and create a shared container.

```csharp
await using var guest = await ZoneTreeBlobClient.ConnectAsync(new()
{
    Host = "192.168.1.10",
    Anonymous = true,
    AllowUnencryptedTcp = true
});
var shared = await guest.GetOrCreateContainerAsync("shared");
await shared.UploadAsync("hello.txt", "hello"u8.ToArray());
```

`Anonymous` selects only the container's `Everyone` permissions. Omit
`UserName`, `Password` and `TlsClientCertificate`. If anonymous creation is
disabled, use `GetContainerAsync` with a container shared by its owner.
A failed named login never falls back to anonymous access.

Omit `AllowUnencryptedTcp` for a remote TLS listener. Anonymous connections
can also use `TlsRootCertificate` to validate a private server CA. To use
SCRAM over an unencrypted connection, keep `AllowUnencryptedTcp`, omit
`Anonymous` and supply the account name and password. The client never
retries a failed TLS connection in plaintext.

## Write, read a range and update safely

```csharp
var original = await files.UploadAsync("notes/today.txt", "day one"u8.ToArray(), new()
{
    Conditions = BlobConditions.CreateOnly,
    ContentType = "text/plain",
    Metadata = new Dictionary<string, string> { ["team"] = "support" }
});

await using (var range = await files.DownloadAsync("notes/today.txt", new() { Offset = 4, Length = 3 }))
{
    var part = new byte[3];
    await range.Content.ReadExactlyAsync(part);
    Console.WriteLine(System.Text.Encoding.UTF8.GetString(part)); // one
}

var updated = await files.UploadAsync("notes/today.txt", "day two"u8.ToArray(),
    new() { Conditions = BlobConditions.IfVersion(original.VersionTag) });
```

For large objects, pass a readable stream to `UploadAsync`. Dispose each
download to release its read lease promptly. The range starts at a zero-based
byte offset and is limited by the end of the selected version. An open
download continues to read the same version across an overwrite.

You can run downloads concurrently on one client. Each stream has one
position and checksum state. Alternate between `Read` and `ReadAsync` as
needed. Starting another read on that stream while a read is pending throws
`InvalidOperationException`.
`Read` blocks the caller when the next segment is still arriving. Prefer
`ReadAsync` in asynchronous code. Cancelling a pending read leaves its
segment available for the next call.

### Upload many small blobs

Each `UploadAsync` call waits for its own reply, which limits the rate for
small blobs. `UploadManyAsync` puts many of them in each request:

```csharp
try
{
    var stored = await files.UploadManyAsync(
        records.Select(record => new BlobUploadContent($"records/{record.Id}", record.Bytes)));
}
catch (BlobUploadManyException error)
{
    foreach (var failed in error.Results.Where(result => result.Error != null))
        Console.WriteLine($"{failed.Name}: {failed.Error.Message}");
}
```

It returns the properties of the blobs in the order given. Each blob has its
own options and is stored on its own, so the batch is not atomic. If some blobs
are refused, for example by a condition or a quota, the others are still stored
and `BlobUploadManyException` reports the outcome of each. Any other failure,
such as a cancellation, a lost connection or a storage error, ends the call
with its own exception. Any of the blobs may then have been stored, so check
them or upload them again.

Blobs are stored in no particular order, so use each name once per call. Keep
the bytes unchanged until the call ends. Blobs over 256 KiB go in requests of
their own, and those over 4 MiB one after another, each with several parts at
once.

### Read many small blobs

Each `DownloadAsync` call waits for its own reply, which limits the rate for
small blobs. `DownloadManyAsync` puts many of them in each reply:

```csharp
await foreach (var (name, download) in files.DownloadManyAsync(names))
{
    if (download == null)
        continue; // No blob has this name.
    await using (download)
        await download.Content.CopyToAsync(destination);
}
```

Items arrive in the order of the names. Dispose each download after reading
it. It stays readable after the loop moves on. The client reads a few batches
ahead, so a blob may be read before the loop reaches it. Blobs over 256 KiB,
multipart blobs and append blobs open one at a time as the loop reaches them.

### Delete many blobs

`DeleteManyAsync` puts up to 1,024 deletes in each request. To delete
everything under a prefix, list the names first:

```csharp
var names = new List<string>();
await foreach (var blob in files.EnumerateAsync("records/"))
    names.Add(blob.Name);
var deleted = await files.DeleteManyAsync(names);
Console.WriteLine($"Deleted {deleted.Count(done => done)} blobs.");
```

It returns a value for each name, in the order given: `true` if the blob was
deleted, `false` if there was none. To delete a blob only if it has not
changed, pass its version tag as a condition:

```csharp
try
{
    await files.DeleteManyAsync(
        seen.Select(blob => new BlobDeletion(blob.Name, BlobConditions.IfVersion(blob.VersionTag))));
}
catch (BlobDeleteManyException error)
{
    foreach (var kept in error.Results.Where(result => result.Error != null))
        Console.WriteLine($"{kept.Name}: {kept.Error.Message}");
}
```

Each blob is deleted on its own, so the batch is not atomic. If some deletes
are refused, by a condition or an invalid name, the others are still done and
`BlobDeleteManyException` reports the outcome of each. Any other failure ends
the call with its own exception, and any of the blobs may then have been
deleted. You can repeat the call. Use each name once per call. With versioning
enabled, each blob keeps its earlier versions and gets a delete marker.

### Handle failed conditions

A failed condition throws `BlobConditionFailedException`. Read the current
properties with `GetPropertiesAsync` before deciding whether to merge or retry.
An upload replaces the metadata too. A version tag identifies a write and
the checksum describes the content or its parts.

## Make a batch durable

In the default `Normal` mode, successful writes are visible immediately and
survive a server process crash. Power loss can undo recent writes. Await the
writes you care about, then sync once before reporting the batch as durable.

```csharp
await Task.WhenAll(
    files.UploadAsync("batch/a", "first"u8.ToArray()),
    files.UploadAsync("batch/b", "second"u8.ToArray()));
await client.SyncWalAsync();
```

Any authenticated client can sync. The embedded host can also call
`await server.SyncWalAsync();`. Both calls cover completed writes from all
connections and containers. Writes still in progress may miss the sync.
Each write remains independent, so a failed batch can leave some writes
visible. If the sync fails or is cancelled, retry the sync before relying on
durability. The server can also [sync every write](storage.md#write-durability).

## Resume a multipart upload

```csharp
var upload = await files.BeginUploadAsync("reports/weekly.csv");
var uploadId = upload.Id;
await upload.UploadPartAsync(1, "day,total\n"u8.ToArray());

// A later process can reopen the same container and resume with the saved ID.
var resumed = await files.ResumeUploadAsync(uploadId);
var present = await resumed.GetPartsAsync();
if (!present.Any(p => p.Number == 2))
    await resumed.UploadPartAsync(2, "Monday,24\n"u8.ToArray());
await resumed.CompleteAsync();
```

Persist the ID outside the process. Parts may arrive in parallel and out of
order. Uploading the same number replaces that part. Completion publishes the
blob in part-number order. Pass an ascending list of numbers to keep only
those parts. Until completion, an existing destination stays visible.

Use `EnumerateUploadsAsync` to find pending uploads and `AbortAsync` to
discard one. Pending parts count against the byte quota. Interrupted
ordinary stream uploads are cleaned up separately. A pending upload stays
until it completes or is aborted, unless the container has a
[retention rule](#delete-old-data-automatically) for idle uploads.

## Append and stage

```csharp
var log = await files.AppendAsync("events/current", "started\n"u8.ToArray(),
    new() { ExpectedSize = 0 });
await files.AppendAsync("events/current", "finished\n"u8.ToArray(),
    new() { ExpectedSize = log.Size });

var stage = await files.StageAsync("draft"u8.ToArray());
var saved = stage.Reference.ToString();
await using (var draft = await files.DownloadAsync(BlobReference.Parse(saved)))
    Console.WriteLine($"Staged {draft.Length} bytes until {stage.ExpiresAt:u}");
```

The first append creates an append blob. An ordinary uploaded blob rejects
appends. Each append changes the version tag. Use the expected size to detect
a concurrent writer or a repeated append.

A stage is unnamed and readable by reference with container read permission.
Cleanup runs on a schedule after expiry. Treat the expiry as the end of
availability. Staging accepts content type and metadata without write conditions.

## Copy, rename and browse

```csharp
await files.CopyAsync("notes/today.txt", "notes/copy.txt");
await files.RenameAsync("notes/copy.txt", "notes/archive/copy.txt",
    destinationConditions: BlobConditions.CreateOnly);

string? token = null;
do
{
    var page = await files.ListAsync(new()
    {
        Prefix = "notes/", Delimiter = "/", PageSize = 100, ContinuationToken = token
    });
    foreach (var prefix in page.Prefixes) Console.WriteLine(prefix);
    foreach (var item in page.Blobs) Console.WriteLine($"{item.Name} {item.Size}");
    token = page.ContinuationToken;
} while (token != null);
```

A slash is part of the name. A delimiter groups prefixes for browsing.
Keep the prefix and delimiter unchanged across pages. Use
`EnumerateAsync("notes/")` for a flat asynchronous enumeration.

Call `CopyAsync` on the destination container. Set `SourceContainer` and
`SourceVersionTag` to copy from another container or a historical version.
The caller needs source read and destination write permissions.
`RenameAsync` moves the current record within a container, preserves the
tag and leaves earlier versions under their original name.

## Read and restore history

```csharp
await foreach (var version in files.EnumerateVersionsAsync("notes/today.txt"))
    Console.WriteLine($"{version.VersionTag} current={version.IsCurrent} deleted={version.IsDeleteMarker}");

await using (var previous = await files.DownloadAsync("notes/today.txt",
    new() { VersionTag = original.VersionTag }))
    Console.WriteLine(previous.Length);

await files.RestoreVersionAsync("notes/today.txt", original.VersionTag,
    BlobConditions.IfVersion(updated.VersionTag));
```

With versioning enabled, overwrites retain the prior version. Deletion adds
a delete marker. Select an earlier data version to restore it.
`DeleteVersionAsync` permanently removes an earlier version or marker.
`DeleteAsync` removes the current blob. Turning versioning off keeps existing history.

## Delete old data automatically

By default a container keeps every blob, earlier version and pending
multipart upload until you delete it. Retention rules delete old ones for you:

```csharp
await client.SetContainerRetentionAsync("manual", new()
{
    Expiration =
    [
        new() { Prefix = "temp/", MaximumAge = TimeSpan.FromDays(30) },
        new() { Prefix = "logs/", MaximumAge = TimeSpan.FromDays(90) }
    ],
    MaximumVersions = 10,
    MaximumVersionAge = TimeSpan.FromDays(90),
    MaximumUploadIdleTime = TimeSpan.FromDays(7)
});
```

| Rule | What it deletes |
| --- | --- |
| `Expiration` | Blobs whose name starts with `Prefix`, this long after their `LastModified`. |
| `MaximumVersions` | Earlier versions of a blob beyond this number, oldest first. Zero keeps none. |
| `MaximumVersionAge` | Earlier versions and delete markers this long after the overwrite or delete that created them. The upload time does not matter. |
| `MaximumUploadIdleTime` | Multipart uploads that stored no new part for this long. Resuming an upload or sending an unfinished part does not count, so allow more time than your slowest part takes. |

Rules you leave out do nothing. A version is deleted as soon as either version
rule applies to it. Only `Expiration` deletes current versions. Delete markers
do not count toward `MaximumVersions`, so with a limit of one or more you can
still restore a deleted blob until its versions reach the age limit.

Each call replaces all the rules, and `null` removes them. You can also set
`Retention` when you create the container. New rules apply to existing data
too. The server applies them in a
[scheduled sweep](storage.md#storage-settings), hourly by default, so old data
can stay a little longer than a rule says.

### Expire blobs

Check the prefix with `EnumerateAsync` before you set a rule, because every
blob it lists is deleted once it is old enough:

- **Versioning.** With versioning, an expired blob becomes an earlier version,
  as if you had deleted it. You can restore it until a version rule removes it.
  Without versioning it is gone for good, like everything the other rules
  delete.
- **Prefix.** It matches as text. `temp/` covers a folder, while `temp` also
  covers `template.txt`. An empty prefix, `""`, covers the whole container. A
  rule without a prefix is refused.
- **Age.** Uploads, copies and appends set `LastModified`. Renames and restores
  keep it, so an old blob that you rename into `temp/` or restore there is
  deleted by the next sweep. To keep it, copy it to a name that no rule covers.
- **Several rules.** If more than one covers a blob, the shortest time counts.
  A container can have 100 of them.

Staged blobs and unfinished uploads have their own times and are not affected.
A download that is already open can finish.

## Permissions and quotas

```csharp
await client.SetContainerPermissionsAsync("manual", new()
{
    Principals = new Dictionary<string, BlobPermissions>
    {
        ["admin"] = BlobPermissions.All,
        ["reader"] = BlobPermissions.Read,
        ["ingest"] = BlobPermissions.Write
    }
});
await client.SetContainerQuotaAsync("manual", new()
{
    MaximumBlobs = 100_000,
    MaximumBytes = 10L * 1024 * 1024 * 1024
});
var usage = await files.GetStatisticsAsync();
Console.WriteLine($"Quota bytes used: {usage.Bytes + usage.VersionBytes + usage.UploadBytes}");
```

The permissions call replaces the entire grant set. Individual grants add to
`Everyone`. Read permits listing, downloading and reading history. Write permits
mutations including deletion. Administer controls grants, versioning, quotas,
retention rules and removal of the container. Each permission is independent.
Administrators have server-wide access. Create logins with
[ztblobd user](ztblobd.md#accounts) or the account API below.

A quota breach raises `BlobQuotaExceededException`. Lowering a quota does
not remove data. Deletes and writes that add nothing to the exceeded bound
remain possible. Pass `null` to remove the quota.

## Manage accounts online

Both `ZoneTreeBlobClient` and `ZoneTreeBlobServer` implement
[`IBlobUserManagement`](../src/ZoneTree.BlobStorage/IBlobUserManagement.cs).
Remote administration requires an enabled administrator. The embedded host
can call these methods directly. The login list includes names, grants,
disabled status and `IsCertificateOnly`. The client derives a salted SCRAM verifier locally for
password changes and password account creation.

```csharp
IBlobUserManagement users = client;
var initialPassword = Environment.GetEnvironmentVariable("ZTBLOBD_USER_PASSWORD")
    ?? throw new InvalidOperationException("Set ZTBLOBD_USER_PASSWORD.");
await users.CreateUserAsync("ingest", initialPassword);
await users.SetPermissionsAsync("ingest", new() { CanCreate = true });
foreach (var account in await users.GetUsersAsync())
    Console.WriteLine($"{account.Name} disabled={account.IsDisabled}");
```

| Method | Effect |
| --- | --- |
| `SetPermissionsAsync` | Replaces `IsAdmin`, `CanCreate` and `CanBackUp`, which allows only [pulling backups](backup.md#pull-backups-to-your-own-machine) of the server. Omitted flags default to false. Connected users see the change on the next request. |
| `CreateCertificateUserAsync` | Creates a certificate-only account for a VerifyFull listener. |
| `ChangePasswordAsync` | Converts a certificate-only account to a password account. Preserves grants and disabled status. Reconnect with the new password. |
| `DisableUserAsync` / `EnableUserAsync` | Blocks or allows login while preserving existing grants. |
| `DisconnectUserAsync` | Ends current sessions. The user can sign in again. |
| `DeleteUserAsync` | Removes the login and its explicit grants from all containers. Blobs and grants to `Everyone` remain. |

Password changes, disabling, deletion and forced disconnects revoke all
sessions for the affected user. In-flight operations may already have
committed. If the affected account is your own, the client closes after
acknowledgement. Open a new connection for further calls. The server rejects
any attempt to remove, disable or demote the last enabled administrator.

## Drain the server

`await client.DrainAsync(TimeSpan.FromSeconds(30))` requires administrator
access. It returns the number of busy connections interrupted at the deadline.
Omit the timeout to use the server default. The command closes this connection
too. Cancelling the wait leaves the [drain](ztblobd.md#graceful-drain) running.

## Inspect and compact storage

An administrator can inspect the shared metadata tree and wait for a checkpoint
while clients continue to read and write blobs.

```csharp
var status = await client.Maintenance.GetStatusAsync();
Console.WriteLine($"Records in memory = {status.InMemoryRecordCount}");
await client.Maintenance.CheckpointAsync();
```

After bulk deletes, use `await client.Maintenance.CompactAsync();` to compact
fragmented volumes and then checkpoint and merge the shared metadata.
Use `CompactVolumesAsync()` or `CompactMetadataAsync()` for just one step.
Active readers keep their files until they finish.

The embedded host exposes the same [maintenance operations](storage.md#storage-maintenance)
through `server.Maintenance`. Cancelling a wait leaves active merges running.

## Limits

| Item | Limit |
| --- | --- |
| Container name | 256 UTF-16 code units, no control characters or blank names |
| Blob name | 1,024 UTF-16 code units |
| Content type | 8,192 UTF-16 code units |
| Metadata | 8,192 UTF-16 code units across keys and values |
| Listing | 1,000 entries by default, up to 5,000 including grouped prefixes |
| Multipart upload | 10,000 parts numbered from 1, up to 5 GiB per part |
| Append blob | 50,000 appends, up to 5 GiB each |

For error handling, see the [exception types](../src/ZoneTree.BlobStorage/BlobExceptions.cs).
To encrypt blobs before they leave your application, see
[Client encryption](encryption.md).

A missing blob, a failed condition, a quota failure and detected corruption
have distinct exceptions. After an interrupted completion, check the destination
and the pending upload before resending data.
