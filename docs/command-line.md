# Blobs from the command line

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md) · [Encryption](encryption.md)

`ztblobd` can also work with the blobs of a server, on this machine or another
one. You need no .NET and no code.

```sh
ztblobd container create media
ztblobd blob upload report.pdf media/reports/
ztblobd blob list media/reports/
ztblobd blob download media/reports/report.pdf
```

Name a blob as `container/name`. A name that ends with a slash is a folder, and
a container alone is all of it. `ztblobd blob --help` lists every option.

## Choose the server

Without options, the commands use port 7800 of this machine and the login
`admin`, and ask for the password. For another server:

```sh
ztblobd blob list media --server media.example.com --user alice
```

Other machines are reached over TLS. Use `--tls-root-certificate` for a private
CA, or `--allow-unencrypted-tcp` inside a VPN. `--data ./data` finds a server on
this machine by its configuration, and prefers its Unix socket. `--server
unix:/path` uses a socket directly.

Each option can also be a variable, so that you give it once:

```sh
export ZTBLOBD_SERVER=media.example.com ZTBLOBD_USER=alice
export ZTBLOBD_PASSWORD_FILE=~/.config/media-password
ztblobd blob list media
```

In PowerShell, set a variable with `$env:ZTBLOBD_SERVER = "media.example.com"`.

Make the password file with [`ztblobd protect-password`](ztblobd.md#password-files).

## Upload

```sh
ztblobd blob upload a.jpg b.jpg media/photos/
ztblobd blob upload ./photos media/photos/
ztblobd blob upload report.pdf media/reports/2026.pdf --content-type application/pdf
```

What is in a directory goes directly into the folder. A single file can get
another name.

Blobs with the same name are replaced. With `--skip-existing` they stay, which
also lets you go on after an interrupted upload of a directory. It compares names
only, so a file that changed is skipped too.

Links, pipes and devices in a directory are not uploaded. The command says so,
uploads the rest and returns 1. Empty directories are left out, as folders exist
only through the blobs in them.

On Windows, `\` in the path of a file becomes `/` in the name of its blob.

## Download

```sh
ztblobd blob download media/reports/2026.pdf
ztblobd blob download media/reports/2026.pdf copy.pdf
ztblobd blob download media/photos/ ./photos
```

A file appears once it is complete and its checksums are right, so an error or
Ctrl+C keeps the file that was there.

Files with the same name are replaced, unless you add `--skip-existing`. In a
folder, a blob whose name cannot be a file, such as `a/../b`, is reported and left
out. On Windows that includes names with characters such as `:` or `?`, and the
second of two names that differ only in upper and lower case.

## Use pipes

`-` stands for standard input or output, so a backup goes straight into a blob
and back, without a temporary file.

A directory as one archive, with `tar`:

```sh
tar cz ./photos | ztblobd blob upload - media/photos.tar.gz
mkdir restored
ztblobd blob download media/photos.tar.gz - | tar xz -C ./restored
```

A ZoneTree.Sql database, with its `ztsql` client:

```sh
ztsql ./shop -c .dump | ztblobd blob upload - media/dumps/shop.sql
ztblobd blob download media/dumps/shop.sql - | ztsql ./shop-copy -f -
```

For a database on a server, use its address, such as
`zt://admin@db.example.com/shop`, in place of `./shop`, and set
`ZTSQL_PASSWORD`.

A PostgreSQL database, with its own tools:

```sh
pg_dump shop | ztblobd blob upload - media/dumps/shop-pg.sql
createdb shop_copy
ztblobd blob download media/dumps/shop-pg.sql - | psql shop_copy
```

Give the password for an upload with a file or a variable, as standard input has
the content. In a script, use `set -o pipefail` to notice an error on either
side. If the first program fails, the upload still stores what it received.

On Windows, PowerShell 7.4 or later and the Command Prompt pass such content on
unchanged. Older versions of PowerShell, such as the one that comes with Windows,
treat it as text and damage it. Name a file instead of using `-` there.

## List, copy, rename and delete

```sh
ztblobd blob list media
ztblobd blob list media/photos/ --recursive
ztblobd blob show media/photos/a.jpg
ztblobd blob copy media/photos/a.jpg archive/2026/
ztblobd blob rename media/photos/a.jpg media/photos/b.jpg
ztblobd blob delete media/photos/b.jpg
ztblobd blob delete media/photos/ --recursive
```

A listing has the time, the size in bytes and the name of each blob, in columns
that scripts can split at spaces. The name comes last, as it can have spaces too.
Control characters in names are shown as `\u001b`.

Copies stay on the server, so their contents are not transferred. In a terminal,
`--recursive` asks before it deletes. In a script it does not ask.

## Get earlier versions back

This needs a container with versioning. It works for deleted blobs too:

```sh
ztblobd blob list media/reports/2026.pdf --versions
ztblobd blob restore media/reports/2026.pdf --version <version>
```

`show`, `download`, `copy` and `delete` also take `--version`.

## Containers

```sh
ztblobd container create media --versioning
ztblobd container grant media alice read,write
ztblobd container grant media read --everyone
ztblobd container show media
ztblobd container delete media --recursive
```

`grant` replaces what the user or everyone had before. `none` takes it all back.
Set [quotas](client.md#permissions-and-quotas) and
[retention rules](client.md#delete-old-data-automatically) with the .NET
client.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Everything was done. |
| 1 | Something failed. In a folder, the other files were still transferred. |
| 2 | The command or one of its options is wrong. |
| 130 | Interrupted with Ctrl+C or SIGTERM. |

After a lost connection or an exceeded quota, a transfer of a folder stops, as the
other files would fail too. Run it again with `--skip-existing` to go on.
