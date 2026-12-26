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

The runs used an Intel Core Ultra 7 265KF with 20 logical CPUs, 62 GiB available to
Linux, a Samsung 9100 PRO 1 TB NVMe drive with ext4, kernel 7.3.0-15-generic
and SDK 11.0.101. Sixteen workers shared one authenticated IPv4 TCP loopback
connection without TLS. The client and daemon ran on the same host.

## Process memory

| Run | Client peak RSS | Daemon peak RSS |
| --- | ---: | ---: |
| Full suite | 1,009.3 MiB | 1,976.9 MiB |
| Longer inline run | 739.6 MiB | 10,765.8 MiB |
| Volume run | 699.6 MiB | 866.4 MiB |
| Raw file writes | 43.8 MiB | 27.5 MiB |

Each row above uses the highest observed resident set size (RSS) for each
process through the last measurement. The peaks may occur at different
times. Each suite starts fresh processes and retains data across its three
rounds. The inline run stores six million measured blobs containing
about 14,648 MiB of payload plus warmup data. The raw run writes from the
client process while the daemon stays idle.

Daemon peak RSS in the inline run reached 6,238.6 MiB after round one,
9,281.8 MiB after round two and 10,765.8 MiB after round three. Inline bytes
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
| 64 KiB | 4,049 | 363 | 1,488 |
| 1 MiB | 4,865 | 2,790 | 2,278 |
| 4 MiB | 4,542 | 3,849 | 3,944 |

```sh
./scripts/benchmark.sh --workload raw --rounds 3 --sizes-kib 64,1024,4096 --mib 1024
```

[Raw file measurements](benchmarks/raw-linux-x64.csv) use one sequential
writer, a fresh file on the same filesystem and the same seeded buffers.
`raw` uses buffered writes and a single final disk flush. `raw-16` also
flushes after each group of 16 writes. The CSV separates the final flush
from the write loop for both. The fixed group size illustrates the cost of
sync frequency. Actual volume flush batches vary with request timing.

Blob uploads also pay for TCP framing, checksums and metadata. See
[adaptive volume writes](#adaptive-volume-writes) for how volume writes use
the WAL.

## Full suite

```sh
./scripts/benchmark.sh --rounds 3 --sizes-kib 1,4,16,64,256,1024,4096,16384 --mib 1024
```

[Full CSV from all three rounds](benchmarks/native-aot-linux-x64.csv)

The operation tables below show medians of three per-round measurements.
Throughput and latency exclude the separately timed **Sync** column, one
`SyncWalAsync()` per write batch. Before sync, power loss can undo recent
writes. Downloads use warm caches immediately after upload.

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 20,000 | 177,715 | 173.55 | 0.067 | 0.199 | 0.306 | 14.032 |
| download | 1 KiB | 20,000 | 212,983 | 207.99 | 0.052 | 0.163 | 0.221 | — |
| upload-many | 1 KiB | 20,000 | 708,223 | 691.62 | — | — | — | 5.591 |
| download-many | 1 KiB | 20,000 | 3,343,922 | 3,265.55 | — | — | — | — |
| upload | 4 KiB | 20,000 | 120,432 | 470.44 | 0.101 | 0.246 | 0.418 | 13.835 |
| download | 4 KiB | 20,000 | 183,683 | 717.51 | 0.068 | 0.168 | 0.227 | — |
| upload-many | 4 KiB | 20,000 | 293,697 | 1,147.26 | — | — | — | 15.640 |
| download-many | 4 KiB | 20,000 | 1,282,068 | 5,008.08 | — | — | — | — |
| upload | 16 KiB | 20,000 | 76,260 | 1,191.56 | 0.175 | 0.445 | 0.860 | 29.082 |
| download | 16 KiB | 20,000 | 134,309 | 2,098.58 | 0.099 | 0.219 | 0.287 | — |
| upload-many | 16 KiB | 20,000 | 95,381 | 1,490.32 | — | — | — | 32.857 |
| download-many | 16 KiB | 20,000 | 323,688 | 5,057.63 | — | — | — | — |
| upload | 64 KiB | 16,384 | 26,224 | 1,638.97 | 0.539 | 1.015 | 1.868 | 63.386 |
| download | 64 KiB | 16,384 | 69,018 | 4,313.61 | 0.212 | 0.377 | 0.474 | — |
| upload-many | 64 KiB | 16,384 | 25,325 | 1,582.83 | — | — | — | 47.576 |
| download-many | 64 KiB | 16,384 | 81,494 | 5,093.38 | — | — | — | — |
| upload | 256 KiB | 4,096 | 7,951 | 1,987.74 | 1.603 | 2.926 | 13.899 | 86.367 |
| download | 256 KiB | 4,096 | 22,327 | 5,581.87 | 0.641 | 1.171 | 1.933 | — |
| upload-many | 256 KiB | 4,096 | 8,527 | 2,131.80 | — | — | — | 53.584 |
| download-many | 256 KiB | 4,096 | 20,540 | 5,135.06 | — | — | — | — |
| upload | 1 MiB | 1,024 | 2,292 | 2,291.63 | 6.690 | 8.894 | 10.728 | 2.542 |
| download | 1 MiB | 1,024 | 4,834 | 4,833.99 | 3.120 | 5.060 | 6.094 | — |
| upload-many | 1 MiB | 1,024 | 2,591 | 2,590.72 | — | — | — | 2.659 |
| download-many | 1 MiB | 1,024 | 4,891 | 4,891.29 | — | — | — | — |
| upload | 4 MiB | 256 | 996 | 3,984.76 | 14.076 | 21.197 | 27.146 | 2.594 |
| download | 4 MiB | 256 | 1,292 | 5,169.52 | 11.912 | 16.655 | 18.527 | — |
| upload-many | 4 MiB | 256 | 995 | 3,979.64 | — | — | — | 2.545 |
| download-many | 4 MiB | 256 | 1,281 | 5,123.52 | — | — | — | — |
| upload | 16 MiB | 64 | 245 | 3,917.86 | 61.312 | 74.657 | 80.659 | 2.565 |
| download | 16 MiB | 64 | 300 | 4,803.67 | 52.083 | 69.375 | 77.109 | — |
| upload-many | 16 MiB | 64 | 242 | 3,867.33 | — | — | — | 2.481 |
| download-many | 16 MiB | 64 | 306 | 4,901.29 | — | — | — | — |
| head | — | 20,000 | 236,469 | — | 0.043 | 0.138 | 0.213 | — |
| list | — | 20,000 | 86,256 | — | 0.142 | 0.385 | 0.595 | — |
| rename | — | 20,000 | 168,455 | — | 0.077 | 0.197 | 0.279 | 4.406 |
| delete | — | 20,000 | 228,210 | — | 0.049 | 0.142 | 0.211 | 3.439 |
| append | 1 KiB | 20,000 | 118,566 | 115.79 | 0.108 | 0.286 | 0.446 | 5.584 |

Some rows finish in a fraction of a second. Each 16 MiB row has only 64
samples, so its p99 is the slowest request in that round. Increase
`--mib` for more large-object samples.

## Longer run for inline blobs

Each row measures 500,000 blobs per round.

```sh
./scripts/benchmark.sh --workload transfer --rounds 3 --sizes-kib 1,4 --operations 500000 --mib 2048
```

[Inline CSV from all three rounds](benchmarks/inline-linux-x64.csv)

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 500,000 | 151,699 | 148.14 | 0.076 | 0.201 | 0.304 | 22.107 |
| download | 1 KiB | 500,000 | 197,980 | 193.34 | 0.056 | 0.168 | 0.249 | — |
| upload-many | 1 KiB | 500,000 | 653,073 | 637.77 | — | — | — | 28.655 |
| download-many | 1 KiB | 500,000 | 2,106,324 | 2,056.96 | — | — | — | — |
| upload | 4 KiB | 500,000 | 100,886 | 394.09 | 0.113 | 0.273 | 0.424 | 36.820 |
| download | 4 KiB | 500,000 | 174,378 | 681.16 | 0.069 | 0.182 | 0.259 | — |
| upload-many | 4 KiB | 500,000 | 331,894 | 1,296.46 | — | — | — | 26.020 |
| download-many | 4 KiB | 500,000 | 990,700 | 3,869.92 | — | — | — | — |

## Adaptive volume writes

This separate run used the same host with 16 workers and normal durability.
The [volume CSV](benchmarks/volume-linux-x64.csv) includes all three rounds.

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
| 64 KiB | 1,305.58 | 1,173.43 | 4,285.70 | 2.437 | 85.919 |
| 65 KiB | 1,680.69 | 1,384.90 | 4,254.86 | 2.049 | 74.372 |
| 128 KiB | 1,897.93 | 1,643.58 | 5,215.09 | 4.696 | 83.493 |
| 256 KiB | 1,973.51 | 1,850.16 | 5,534.73 | 11.564 | 56.618 |
| 512 KiB | 2,009.89 | 1,818.85 | 4,627.09 | 20.132 | 53.514 |
| 513 KiB | 1,335.15 | 1,330.49 | 4,562.18 | 9.826 | 2.594 |
| 1,024 KiB | 2,269.50 | 2,253.95 | 4,683.51 | 11.253 | 2.509 |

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
  In `upload-many` and `download-many` rows each worker transfers its share of
  the blobs with one [`UploadManyAsync`](client.md#upload-many-small-blobs) or
  [`DownloadManyAsync`](client.md#read-many-small-blobs) call. These rows have
  no latency columns because blobs share requests and replies.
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
