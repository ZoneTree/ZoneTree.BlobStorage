# Client encryption

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Command line](command-line.md) · [Backup](backup.md)

Your application can encrypt blobs before it sends them. The server, its disk
and its backups then have only encrypted contents, content types and metadata.
The server never gets the key.

Use this if you store blobs or backups on a machine that you do not fully
trust. To protect a stolen disk, an encrypted disk such as LUKS is simpler. It
covers everything on it and needs no keys in your applications.

**If you lose the key, the blobs are lost.** Keep a copy of it, apart from the
server and its backups.

## Encrypt a container

Create a key once and keep its text in a secret store, or in a file that only
your application can read:

```csharp
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;

Console.WriteLine(BlobEncryptionKey.Create("2026").Export());
```

The name, here `2026`, is stored with each blob and says which key opens it.

```csharp
await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
{
    UserName = "admin",
    Password = Environment.GetEnvironmentVariable("ZTBLOB_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTBLOB_PASSWORD.")
});
var key = BlobEncryptionKey.Parse(Environment.GetEnvironmentVariable("BLOB_KEY")
    ?? throw new InvalidOperationException("Set BLOB_KEY."));

var container = await client.GetOrCreateContainerAsync("private");
var files = container.WithEncryption(key);

await files.UploadAsync("report.pdf", File.OpenRead("report.pdf"));
await using var part = await files.DownloadAsync("report.pdf", new() { Offset = 5_000_000, Length = 1_000 });
```

`files` works like any other container. It also works with an
[embedded server](storage.md#embed-the-server), whose application connects with
the same client. A partial download gets only the pieces of 64 KiB that it
needs.

You can do this with a container that already has blobs. They can still be read
through `files`, and they stay unencrypted until you upload them again through
it. Copies and renames leave them as they are.

## Hide the names too

Names stay readable unless you give a key for them:

```csharp
var hidden = container.WithEncryption(new BlobEncryptionOptions { Key = key, NameKey = key });
await hidden.UploadAsync("customers/acme/report.pdf", content);
```

The server then sees a name such as `Xk29fQ…/p7LmZa…/Qw81sT…`. Your application
still uses the real one. Each folder is encrypted on its own, which has these
effects:

- A listing takes whole folders as its prefix, such as `customers/acme/`, and
  only a slash as its delimiter.
- Listings are not in the order of the names.
- Names must be shorter. One without folders can have 752 bytes, and each folder
  takes 22 characters more than its text.
- The server still sees how many folders and blobs there are, which blobs share
  a folder, and about how long the names are.

Decide this while the container is empty, and keep `NameKey` when you change
`Key`. With another name key, or none, the blobs there are cannot be found. A
blob with a readable name cannot be found either, and makes listings fail.

## Use the command line

Put the text of the key in a file that only you can read, and name it with
`--key-file`. To make a new key without .NET:

```sh
(umask 077; echo "2026:$(openssl rand -base64 32)" > blob.key)
ztblobd blob upload ./contracts private --key-file blob.key
```

Add `--name-key-file` if the names are encrypted, and repeat `--key-file` for
older keys after the current one. Without the key, `ztblobd` refuses to
download, copy or rename an encrypted blob.

## Change the key

1. Give every application that writes to the container the new key, and the old
   one to read with:

   ```csharp
   var changing = container.WithEncryption(new BlobEncryptionOptions
   {
       Key = newKey,
       OlderKeys = [key]
   });
   ```

2. Move the blobs that are there to the new key:

   ```csharp
   Console.WriteLine($"Changed {await changing.ChangeKeyAsync()} blobs.");
   ```

This includes earlier versions, and leaves unencrypted blobs as they are. It
moves no contents, so it is quick, and the next backup sends no contents again.
It needs read and write access.

Keep the old key as long as you have backups from before the change, or uploads
in parts that began before it. Someone who has both the old key and a copy of the
old data can still read that data.

## What is different

| Feature | With encryption |
| --- | --- |
| Sizes and checksums | Properties give the real size. Listings and quotas use the encrypted size, about 0.04% larger and at least 28 bytes. Checksums are those of the encrypted bytes. |
| Content type and metadata | Encrypted. Together they can have about 6,000 bytes. Listings show no content type, but properties do. |
| Copy | The server still copies the contents. Another source container must use the same keys. |
| Copy and rename | Need read access to the blob too. |
| Uploads in parts | Can be resumed by any client that has the key. |
| Append | Not supported. |
| [Expiration rules](client.md#expire-blobs) | Work as usual. With encrypted names, use only an empty prefix, because the server compares it with the encrypted names. |
| Blobs that are not encrypted | Read as they are. Uploads are always encrypted. |

## What is protected

| Someone who has | Can | Cannot |
| --- | --- | --- |
| The disk, a backup or control of the server | See sizes, times, key names, and blob names unless they are encrypted. Delete blobs, give an earlier version of one, or put an unencrypted one in its place. | Read contents, content types or metadata. Change, cut off or swap encrypted contents without an error at the reader. |
| The key and access to the server | Read and write everything | |

An encrypted blob that needs another key, or was renamed or copied without the
key, fails with `BlobDecryptionException`. Encrypted contents that were changed
or cut off fail with `BlobCorruptionException`. A partial download checks what
it reads.

## How it works

Each blob has its own random key, which encrypts its contents with AES-256-GCM in
pieces of 64 KiB. A piece is bound to its place and says whether it is the last
one. The blob's key, content type and metadata are encrypted with your key and
stored as the metadata entry `zonetree-encryption`. That entry is bound to the
container and the blob's name. This is why a new key or a new name changes only
the entry, and not the contents.

Encrypted names use a keyed SHA-256 hash of the folder and the name, so equal
names give equal results only within the same folder and container.
