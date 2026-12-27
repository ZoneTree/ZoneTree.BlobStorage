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

Make the password file with [`ztblobd protect-password`](ztblobd.md#password-files).

## Upload

```sh
ztblobd blob upload a.jpg b.jpg media/photos/
ztblobd blob upload ./photos media/photos/
ztblobd blob upload report.pdf media/reports/2026.pdf --content-type application/pdf
pg_dump shop | ztblobd blob upload - media/dumps/shop.sql
```

What is in a directory goes directly into the folder. A single file can get
another name. `-` stands for standard input. Give the password with a file or a
variable then.

Blobs with the same name are replaced. With `--skip-existing` they stay, which
also lets you go on after an interrupted upload of a directory. It compares names
only, so a file that changed is skipped too.

Links, pipes and devices in a directory are not uploaded. The command says so,
uploads the rest and returns 1. Empty directories are left out, as folders exist
only through the blobs in them.

## Download

```sh
ztblobd blob download media/reports/2026.pdf
ztblobd blob download media/reports/2026.pdf copy.pdf
ztblobd blob download media/photos/ ./photos
ztblobd blob download media/dumps/shop.sql - | psql shop
```

A file appears once it is complete and its checksums are right, so an error or
Ctrl+C keeps the file that was there. Into a pipe, the bytes go as they come. Check
the exit code there, as with `set -o pipefail`.

Files with the same name are replaced, unless you add `--skip-existing`. In a
folder, a blob whose name cannot be a file, such as `a/../b`, is reported and left
out.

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
[retention rules](client.md#delete-old-versions-and-idle-uploads) with the .NET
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
