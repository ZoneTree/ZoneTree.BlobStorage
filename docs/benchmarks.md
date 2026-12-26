# Blob storage benchmarks

Run the [benchmark script](../scripts/benchmark.sh) from the repository root.
It publishes `ztblobd` and the [benchmark client](../benchmarks/ZoneTree.BlobStorage.Benchmarks)
as separate .NET 11 Release Native AOT executables. It starts a private daemon
on a loopback port with generated credentials and removes its data on exit.

```sh
./scripts/benchmark.sh
./scripts/benchmark.sh --help
```

Use Linux x64 or Arm64 with the .NET 11 SDK, Clang, zlib development headers,
Bash, `file` and `findmnt`. The script prints timings and saves a timestamped
CSV in `artifacts/benchmarks/`. Use `--output path.csv` to select a new file.
Set `ArtifactsPath` to an absolute directory to put builds and the temporary
database on a particular drive. Allow 20 GiB free for the full three-round run.

## Linux x64 measurements, 2026-12-26

[Revision fcfc432](https://github.com/ZoneTree/ZoneTree.BlobStorage/commit/fcfc432ab42f623502e671c1a03a356d57f3911f)
ran on an Intel Core Ultra 7 265KF with 20 logical CPUs, 62 GiB available to
Linux, a Samsung 9100 PRO 1 TB NVMe drive with ext4, kernel 7.3.0-15-generic
and SDK 11.0.101. Sixteen workers shared one authenticated IPv4 TCP loopback
connection without TLS. The client and daemon ran on the same host.

## Process memory

| Run | Client peak RSS | Daemon peak RSS |
| --- | ---: | ---: |
| Full suite | 492.9 MiB | 1,165.8 MiB |
| Longer inline run | 227.8 MiB | 9,509.6 MiB |
| Raw file writes | 43.4 MiB | 27.5 MiB |

Each row above uses the highest observed resident set size (RSS) for each
process through the last measurement. The peaks may occur at different
times. Each suite starts fresh processes and retains data across its three
rounds. The inline run stores three million measured blobs containing
about 7,324 MiB of payload plus warmup data. The raw run writes from the
client process while the daemon stays idle.

Daemon peak RSS in the inline run reached 4,401.1 MiB after round one,
6,433.1 MiB after round two and 9,509.6 MiB after round three. Inline bytes
live in ZoneTree records. The default [segment limits](storage.md#metadata-engine-settings)
count records and impose no fixed byte limit. This growing dataset does
not measure steady-state memory under repeated overwrites.

The CSV columns `client_peak_rss_mib` and `server_peak_rss_mib` track
the running maximum of `Process.PeakWorkingSet64` and sampled RSS.
They include startup, warmup and prior operations. Use a fresh invocation
for the peak of an isolated workload. The `client_rss_mib` and
`server_rss_mib` columns show current resident memory at each sample.

## Raw write reference

All rates in this table are **MiB/s including the final sync**. Each cell
is the median of three 1 GiB batches. For each batch the runner divides
payload MiB by the sum of elapsed seconds and final sync seconds.

| Payload | Raw, final sync | Raw, sync every 16 | Blob upload incl. WAL sync |
| --- | ---: | ---: | ---: |
| 64 KiB | 4,839 | 369 | 1,429 |
| 1 MiB | 5,142 | 2,660 | 2,273 |
| 4 MiB | 4,630 | 3,887 | 3,966 |

```sh
./scripts/benchmark.sh --workload raw --rounds 3 --sizes-kib 64,1024,4096 --mib 1024
```

[Raw file measurements](benchmarks/raw-linux-x64.csv) use one sequential
writer, a fresh file on the same filesystem and the same seeded buffers.
`raw` uses buffered writes and a single final disk flush. `raw-16` also
flushes after each group of 16 writes. The CSV separates the final flush
from the write loop for both. The fixed group size illustrates the cost of
sync frequency. Actual volume flush batches vary with request timing.

Blob uploads also pay for TCP framing, checksums and metadata. In revision
`fcfc432`, a 64 KiB volume write could log a second copy in the shared WAL
while the volume flush ran in the background. Larger extents waited for
a shared volume flush before publishing metadata. See [adaptive volume
writes](#adaptive-volume-writes) for measurements on the current policy.

## Full suite

```sh
./scripts/benchmark.sh --rounds 3 --sizes-kib 1,4,64,1024,4096,16384 --mib 1024
```

[Full CSV from all three rounds](benchmarks/native-aot-linux-x64.csv)

The operation tables below show medians of three per-round measurements.
Throughput and latency exclude the separately timed **Sync** column, one
`SyncWalAsync()` per write batch. Before sync, power loss can undo recent
writes. Downloads use warm caches immediately after upload.

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 20,000 | 194,895 | 190.33 | 0.058 | 0.160 | 0.291 | 10.233 |
| download | 1 KiB | 20,000 | 204,916 | 200.11 | 0.050 | 0.158 | 0.250 | — |
| upload | 4 KiB | 20,000 | 134,881 | 526.88 | 0.090 | 0.238 | 0.383 | 19.284 |
| download | 4 KiB | 20,000 | 190,532 | 744.27 | 0.069 | 0.162 | 0.245 | — |
| upload | 64 KiB | 16,384 | 26,307 | 1,644.20 | 0.540 | 1.108 | 2.127 | 57.403 |
| download | 64 KiB | 16,384 | 38,475 | 2,404.71 | 0.381 | 0.688 | 0.994 | — |
| upload | 1 MiB | 1,024 | 2,287 | 2,286.88 | 6.627 | 7.915 | 11.653 | 2.528 |
| download | 1 MiB | 1,024 | 5,282 | 5,282.16 | 2.740 | 4.654 | 5.506 | — |
| upload | 4 MiB | 256 | 1,003 | 4,010.04 | 13.764 | 22.886 | 28.171 | 2.767 |
| download | 4 MiB | 256 | 1,403 | 5,612.48 | 11.237 | 14.710 | 17.337 | — |
| upload | 16 MiB | 64 | 255 | 4,080.42 | 60.236 | 69.144 | 73.711 | 2.568 |
| download | 16 MiB | 64 | 334 | 5,344.82 | 47.522 | 57.791 | 78.555 | — |
| head | — | 20,000 | 289,698 | — | 0.038 | 0.122 | 0.168 | — |
| list | — | 20,000 | 97,650 | — | 0.141 | 0.340 | 0.513 | — |
| rename | — | 20,000 | 174,169 | — | 0.075 | 0.187 | 0.291 | 4.222 |
| delete | — | 20,000 | 236,730 | — | 0.048 | 0.141 | 0.206 | 3.465 |
| append | 1 KiB | 20,000 | 131,272 | 128.20 | 0.098 | 0.262 | 0.456 | 5.557 |

Some rows finish in a fraction of a second. Each 16 MiB row has only 64
samples, so its p99 is the slowest request in that round. Increase
`--mib` for more large-object samples.

## Longer run for inline blobs

This run measures 500,000 uploads and 500,000 downloads per size per round.

```sh
./scripts/benchmark.sh --workload transfer --rounds 3 --sizes-kib 1,4 --operations 500000 --mib 2048
```

[Inline CSV from all three rounds](benchmarks/inline-linux-x64.csv)

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 500,000 | 195,230 | 190.65 | 0.055 | 0.165 | 0.294 | 23.992 |
| download | 1 KiB | 500,000 | 247,045 | 241.25 | 0.045 | 0.137 | 0.241 | — |
| upload | 4 KiB | 500,000 | 138,641 | 541.57 | 0.088 | 0.237 | 0.385 | 16.619 |
| download | 4 KiB | 500,000 | 155,031 | 605.59 | 0.062 | 0.179 | 0.341 | — |

## Adaptive volume writes

[Revision 10730ba](https://github.com/ZoneTree/ZoneTree.BlobStorage/commit/10730ba4bb1639d14792fdc4dbe2fe7f51f85649)
ran this separate test on the same host with 16 workers and normal durability.
The [volume CSV](benchmarks/volume-linux-x64.csv) includes all three rounds.
Peak RSS was 150.8 MiB for the client and 575.3 MiB for the daemon.

In [normal mode](storage.md#write-durability), extents up to 64 KiB can
use a temporary WAL copy during the volume flush. For larger extents
through 512 KiB, the server uses that option if the previous flush on the
volume took at least 2 ms. Above 512 KiB, the writer waits for the volume
flush before publishing metadata.

Each column shows the median across rounds. The second upload rate includes
the final `SyncWalAsync()` in each round. The extra WAL traffic can increase
the cost of this sync. Downloads use warm caches.

| Payload | Upload MiB/s | Upload incl. sync MiB/s | Download MiB/s | Upload p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 64 KiB | 1,312.46 | 1,161.92 | 2,207.12 | 2.982 | 58.895 |
| 65 KiB | 1,308.76 | 1,218.38 | 2,140.61 | 6.575 | 58.036 |
| 128 KiB | 1,907.38 | 1,693.23 | 3,045.56 | 7.285 | 67.900 |
| 256 KiB | 2,033.60 | 1,693.35 | 4,333.56 | 12.197 | 78.783 |
| 512 KiB | 1,756.34 | 1,552.95 | 5,006.45 | 33.827 | 58.581 |
| 513 KiB | 1,360.14 | 1,355.55 | 5,036.99 | 9.740 | 2.554 |
| 1,024 KiB | 2,287.43 | 2,274.64 | 5,201.16 | 12.145 | 2.519 |

```sh
./scripts/benchmark.sh --workload transfer --rounds 3 --sizes-kib 64,65,128,256,512,513,1024 --mib 1024
```

## What the runner measures

- **Timing.** Each worker issues the next operation after its previous one
  finishes. Throughput spans the common start signal to the last completion.
  Per-operation latency runs from the client call through completion, including
  reading the entire stream for downloads. Percentiles use nearest rank.
  Startup, authentication, key and payload generation, and warmup are excluded.
- **Transfers.** Each upload uses a fresh key and the same seeded random
  buffer for that size. The defaults store up to 4 KiB inline and larger
  payloads in volumes. Above 4 MiB the client uses the multipart API.
  Downloads drain to `Stream.Null` with client checksum and length checks.
  MiB/s counts payload bytes only.
- **Metadata.** The runner creates empty blobs before timing. Head reads
  properties. List repeatedly fetches the first page of up to 100 blobs and
  counts pages per second. Rename and delete each process distinct keys.
- **Appends.** Each worker appends 1 KiB records to its own log, rolling
  over at the per-blob append limit.
- **Rounds.** Each round creates new containers in the same daemon. Each
  row warms up with at most 512 operations, limited to 32 MiB for payloads
  or one operation for larger blobs. Writes sync after warmup and again
  after measurement. Data accumulates until the script exits.
- **Resources.** CSV CPU columns give process CPU seconds divided by elapsed
  seconds, in logical cores. The CSV includes current RSS and peak RSS for both
  processes after each row, including its sync. It also records the source
  revision, round, worker count, operation count and elapsed time.

## Focus a run

Use `--workload metadata` or `--workload append` to isolate those operations.
For transfers, the count per size and direction is the smaller of
`--operations` and the number of whole blobs that fit in `--mib`.
For example, this measures 4,096 objects per direction with one worker.

```sh
./scripts/benchmark.sh --workload transfer --sizes-kib 1024 --concurrency 1 --mib 4096
```

To add workloads, follow the methods in
[Benchmark.cs](../benchmarks/ZoneTree.BlobStorage.Benchmarks/Benchmark.cs).
Keep setup outside `MeasureAsync` and supply enough keys for the warmup.
The shared method handles workers, sampling, sync and CSV output.
