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
database on a particular drive. Allow 40 GiB free for the full three-round run.

## Linux x64 measurements, 2026-12-26

The runs used an Intel Core Ultra 7 265KF with 20 logical CPUs, 62 GiB available to
Linux, a Samsung 9100 PRO 1 TB NVMe drive with ext4, kernel 7.3.0-15-generic
and SDK 11.0.101. Sixteen workers shared one authenticated IPv4 TCP loopback
connection without TLS. The client and daemon ran on the same host.

## Process memory

| Run | Client peak RSS | Daemon peak RSS |
| --- | ---: | ---: |
| Full suite | 975.3 MiB | 2,079.7 MiB |
| Longer inline run | 688.5 MiB | 9,966.6 MiB |
| Volume run | 675.4 MiB | 945.1 MiB |
| Raw file writes | 43.9 MiB | 27.2 MiB |

Each row above uses the highest observed resident set size (RSS) for each
process through the last measurement. The peaks may occur at different
times. Each suite starts fresh processes and retains data across its three
rounds. The inline run stores six million measured blobs containing
about 14,648 MiB of payload plus warmup data. The raw run writes from the
client process while the daemon stays idle.

Daemon peak RSS in the inline run reached 6,476.8 MiB after round one,
8,174.2 MiB after round two and 9,966.6 MiB after round three. Inline bytes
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
| 64 KiB | 4,838 | 369 | 1,590 |
| 1 MiB | 5,110 | 2,828 | 2,283 |
| 4 MiB | 4,647 | 3,903 | 3,729 |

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
| upload | 1 KiB | 20,000 | 205,902 | 201.08 | 0.057 | 0.167 | 0.270 | 5.475 |
| download | 1 KiB | 20,000 | 222,240 | 217.03 | 0.052 | 0.154 | 0.209 | — |
| upload-many | 1 KiB | 20,000 | 701,796 | 685.35 | — | — | — | 5.559 |
| download-many | 1 KiB | 20,000 | 3,262,323 | 3,185.86 | — | — | — | — |
| upload | 4 KiB | 20,000 | 127,311 | 497.31 | 0.094 | 0.233 | 0.369 | 4.691 |
| download | 4 KiB | 20,000 | 188,640 | 736.88 | 0.066 | 0.166 | 0.222 | — |
| upload-many | 4 KiB | 20,000 | 407,002 | 1,589.85 | — | — | — | 15.495 |
| download-many | 4 KiB | 20,000 | 1,281,501 | 5,005.86 | — | — | — | — |
| upload | 16 KiB | 20,000 | 76,667 | 1,197.91 | 0.163 | 0.400 | 0.647 | 34.326 |
| download | 16 KiB | 20,000 | 137,403 | 2,146.92 | 0.097 | 0.215 | 0.289 | — |
| upload-many | 16 KiB | 20,000 | 89,946 | 1,405.40 | — | — | — | 36.075 |
| download-many | 16 KiB | 20,000 | 335,485 | 5,241.95 | — | — | — | — |
| upload | 64 KiB | 16,384 | 28,102 | 1,756.38 | 0.512 | 0.957 | 1.756 | 45.299 |
| download | 64 KiB | 16,384 | 71,759 | 4,484.96 | 0.208 | 0.341 | 0.433 | — |
| upload-many | 64 KiB | 16,384 | 24,231 | 1,514.43 | — | — | — | 77.265 |
| download-many | 64 KiB | 16,384 | 81,058 | 5,066.13 | — | — | — | — |
| upload | 256 KiB | 4,096 | 9,645 | 2,411.20 | 1.492 | 2.570 | 5.598 | 132.034 |
| download | 256 KiB | 4,096 | 21,923 | 5,480.72 | 0.662 | 1.198 | 2.033 | — |
| upload-many | 256 KiB | 4,096 | 8,843 | 2,210.62 | — | — | — | 43.684 |
| download-many | 256 KiB | 4,096 | 20,888 | 5,222.02 | — | — | — | — |
| upload | 1 MiB | 1,024 | 2,296 | 2,296.22 | 6.566 | 8.726 | 13.659 | 2.733 |
| download | 1 MiB | 1,024 | 4,895 | 4,895.15 | 3.121 | 5.105 | 6.128 | — |
| upload-many | 1 MiB | 1,024 | 2,627 | 2,626.91 | — | — | — | 2.546 |
| download-many | 1 MiB | 1,024 | 4,876 | 4,875.63 | — | — | — | — |
| upload | 4 MiB | 256 | 941 | 3,765.61 | 13.663 | 22.966 | 29.392 | 2.637 |
| download | 4 MiB | 256 | 1,134 | 4,534.77 | 12.231 | 35.046 | 39.863 | — |
| upload-many | 4 MiB | 256 | 943 | 3,770.44 | — | — | — | 2.620 |
| download-many | 4 MiB | 256 | 1,301 | 5,204.16 | — | — | — | — |
| upload | 16 MiB | 64 | 247 | 3,956.63 | 62.085 | 72.496 | 78.666 | 2.547 |
| download | 16 MiB | 64 | 295 | 4,717.50 | 51.889 | 60.970 | 69.092 | — |
| upload-many | 16 MiB | 64 | 240 | 3,835.79 | — | — | — | 2.710 |
| download-many | 16 MiB | 64 | 309 | 4,940.67 | — | — | — | — |
| head | — | 20,000 | 250,558 | — | 0.042 | 0.130 | 0.192 | — |
| list | — | 20,000 | 103,134 | — | 0.133 | 0.324 | 0.476 | — |
| rename | — | 20,000 | 171,154 | — | 0.073 | 0.195 | 0.289 | 4.279 |
| delete | — | 20,000 | 212,248 | — | 0.053 | 0.153 | 0.235 | 3.388 |
| append | 1 KiB | 20,000 | 123,190 | 120.30 | 0.106 | 0.281 | 0.459 | 9.864 |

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
| upload | 1 KiB | 500,000 | 159,681 | 155.94 | 0.062 | 0.177 | 0.285 | 20.328 |
| download | 1 KiB | 500,000 | 207,721 | 202.85 | 0.053 | 0.165 | 0.258 | — |
| upload-many | 1 KiB | 500,000 | 623,183 | 608.58 | — | — | — | 43.275 |
| download-many | 1 KiB | 500,000 | 2,227,928 | 2,175.71 | — | — | — | — |
| upload | 4 KiB | 500,000 | 106,412 | 415.67 | 0.111 | 0.258 | 0.413 | 38.487 |
| download | 4 KiB | 500,000 | 174,595 | 682.01 | 0.068 | 0.180 | 0.262 | — |
| upload-many | 4 KiB | 500,000 | 497,629 | 1,943.86 | — | — | — | 114.174 |
| download-many | 4 KiB | 500,000 | 1,099,936 | 4,296.63 | — | — | — | — |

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
| 64 KiB | 1,314.07 | 1,237.76 | 4,376.99 | 3.243 | 63.179 |
| 65 KiB | 1,653.35 | 1,415.58 | 4,327.02 | 2.107 | 111.918 |
| 128 KiB | 2,398.65 | 1,840.85 | 5,232.10 | 2.449 | 131.802 |
| 256 KiB | 2,249.76 | 1,830.41 | 5,464.57 | 7.729 | 117.582 |
| 512 KiB | 1,976.81 | 1,688.21 | 4,698.80 | 20.287 | 94.907 |
| 513 KiB | 1,326.40 | 1,320.46 | 4,671.08 | 11.454 | 3.054 |
| 1,024 KiB | 2,269.06 | 2,254.89 | 4,937.87 | 11.438 | 2.569 |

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
