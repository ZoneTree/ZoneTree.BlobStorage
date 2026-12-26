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
| Full suite | 861.2 MiB | 1,400.3 MiB |
| Longer inline run | 345.2 MiB | 10,406.2 MiB |
| Volume run | 560.1 MiB | 565.6 MiB |
| Raw file writes | 44.0 MiB | 27.4 MiB |

Each row above uses the highest observed resident set size (RSS) for each
process through the last measurement. The peaks may occur at different
times. Each suite starts fresh processes and retains data across its three
rounds. The inline run stores three million measured blobs containing
about 7,324 MiB of payload plus warmup data. The raw run writes from the
client process while the daemon stays idle.

Daemon peak RSS in the inline run reached 5,011.9 MiB after round one,
8,682.2 MiB after round two and 10,406.2 MiB after round three. Inline bytes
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
| 64 KiB | 4,072 | 371 | 1,453 |
| 1 MiB | 4,819 | 2,741 | 2,297 |
| 4 MiB | 4,479 | 3,895 | 3,876 |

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
| upload | 1 KiB | 20,000 | 184,030 | 179.72 | 0.059 | 0.163 | 0.295 | 14.036 |
| download | 1 KiB | 20,000 | 234,332 | 228.84 | 0.049 | 0.145 | 0.200 | — |
| download-many | 1 KiB | 20,000 | 1,661,268 | 1,622.33 | — | — | — | — |
| upload | 4 KiB | 20,000 | 127,583 | 498.37 | 0.098 | 0.246 | 0.391 | 23.949 |
| download | 4 KiB | 20,000 | 193,649 | 756.44 | 0.067 | 0.155 | 0.239 | — |
| download-many | 4 KiB | 20,000 | 1,214,757 | 4,745.14 | — | — | — | — |
| upload | 16 KiB | 20,000 | 71,813 | 1,122.08 | 0.176 | 0.423 | 0.865 | 36.403 |
| download | 16 KiB | 20,000 | 136,760 | 2,136.87 | 0.099 | 0.217 | 0.292 | — |
| download-many | 16 KiB | 20,000 | 324,487 | 5,070.11 | — | — | — | — |
| upload | 64 KiB | 16,384 | 26,732 | 1,670.77 | 0.543 | 1.042 | 1.733 | 90.955 |
| download | 64 KiB | 16,384 | 71,207 | 4,450.44 | 0.209 | 0.355 | 0.444 | — |
| download-many | 64 KiB | 16,384 | 81,585 | 5,099.05 | — | — | — | — |
| upload | 256 KiB | 4,096 | 9,329 | 2,332.24 | 1.588 | 2.767 | 4.168 | 135.518 |
| download | 256 KiB | 4,096 | 23,387 | 5,846.83 | 0.631 | 1.158 | 1.807 | — |
| download-many | 256 KiB | 4,096 | 20,908 | 5,227.00 | — | — | — | — |
| upload | 1 MiB | 1,024 | 2,310 | 2,310.43 | 6.586 | 8.445 | 10.546 | 2.620 |
| download | 1 MiB | 1,024 | 4,900 | 4,899.82 | 3.055 | 4.750 | 5.580 | — |
| download-many | 1 MiB | 1,024 | 5,089 | 5,088.94 | — | — | — | — |
| upload | 4 MiB | 256 | 979 | 3,914.74 | 14.318 | 23.137 | 28.704 | 2.611 |
| download | 4 MiB | 256 | 1,294 | 5,174.76 | 12.162 | 16.285 | 18.204 | — |
| download-many | 4 MiB | 256 | 1,277 | 5,107.39 | — | — | — | — |
| upload | 16 MiB | 64 | 244 | 3,900.49 | 61.335 | 76.210 | 76.853 | 2.536 |
| download | 16 MiB | 64 | 304 | 4,857.85 | 52.480 | 58.496 | 68.938 | — |
| download-many | 16 MiB | 64 | 311 | 4,970.89 | — | — | — | — |
| head | — | 20,000 | 251,246 | — | 0.043 | 0.137 | 0.210 | — |
| list | — | 20,000 | 94,809 | — | 0.143 | 0.345 | 0.594 | — |
| rename | — | 20,000 | 170,759 | — | 0.076 | 0.199 | 0.305 | 12.775 |
| delete | — | 20,000 | 233,121 | — | 0.048 | 0.138 | 0.192 | 3.441 |
| append | 1 KiB | 20,000 | 120,602 | 117.78 | 0.106 | 0.293 | 0.471 | 12.655 |

Some rows finish in a fraction of a second. Each 16 MiB row has only 64
samples, so its p99 is the slowest request in that round. Increase
`--mib` for more large-object samples.

## Longer run for inline blobs

This run measures 500,000 uploads, 500,000 downloads and 500,000 batch
downloads per size per round.

```sh
./scripts/benchmark.sh --workload transfer --rounds 3 --sizes-kib 1,4 --operations 500000 --mib 2048
```

[Inline CSV from all three rounds](benchmarks/inline-linux-x64.csv)

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 500,000 | 169,425 | 165.45 | 0.070 | 0.194 | 0.300 | 24.302 |
| download | 1 KiB | 500,000 | 203,227 | 198.46 | 0.055 | 0.166 | 0.246 | — |
| download-many | 1 KiB | 500,000 | 3,163,270 | 3,089.13 | — | — | — | — |
| upload | 4 KiB | 500,000 | 125,157 | 488.90 | 0.106 | 0.256 | 0.406 | 35.536 |
| download | 4 KiB | 500,000 | 140,762 | 549.85 | 0.074 | 0.205 | 0.406 | — |
| download-many | 4 KiB | 500,000 | 862,224 | 3,368.06 | — | — | — | — |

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
| 64 KiB | 1,310.12 | 1,176.44 | 4,417.87 | 2.748 | 83.891 |
| 65 KiB | 1,311.15 | 1,268.88 | 4,416.63 | 5.252 | 26.018 |
| 128 KiB | 1,760.71 | 1,643.57 | 5,494.48 | 10.766 | 67.339 |
| 256 KiB | 1,932.04 | 1,622.67 | 5,945.02 | 11.738 | 44.592 |
| 512 KiB | 2,046.54 | 1,676.71 | 4,737.29 | 15.769 | 110.363 |
| 513 KiB | 1,340.58 | 1,336.12 | 4,682.11 | 8.374 | 2.821 |
| 1,024 KiB | 2,308.19 | 2,293.24 | 4,909.46 | 13.396 | 2.892 |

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
  In `download-many` rows each worker reads its share of the names with one
  [`DownloadManyAsync`](client.md#read-many-small-blobs) call. These rows have
  no latency columns because blobs share replies.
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
