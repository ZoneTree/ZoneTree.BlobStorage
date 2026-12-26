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
| Full suite | 997.5 MiB | 2,045.6 MiB |
| Longer inline run | 789.3 MiB | 11,300.0 MiB |
| Volume run | 674.6 MiB | 946.2 MiB |
| Raw file writes | 43.8 MiB | 27.5 MiB |

Each row above uses the highest observed resident set size (RSS) for each
process through the last measurement. The peaks may occur at different
times. Each suite starts fresh processes and retains data across its three
rounds. The inline run stores six million measured blobs containing
about 14,648 MiB of payload plus warmup data. The raw run writes from the
client process while the daemon stays idle.

Daemon peak RSS in the inline run reached 6,771.0 MiB after round one,
8,073.9 MiB after round two and 11,300.0 MiB after round three. Inline bytes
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
| 64 KiB | 4,049 | 363 | 1,484 |
| 1 MiB | 4,865 | 2,790 | 2,303 |
| 4 MiB | 4,542 | 3,849 | 3,821 |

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
| upload | 1 KiB | 20,000 | 175,447 | 171.34 | 0.067 | 0.194 | 0.340 | 5.921 |
| download | 1 KiB | 20,000 | 207,858 | 202.99 | 0.054 | 0.159 | 0.223 | — |
| upload-many | 1 KiB | 20,000 | 1,220,457 | 1,191.85 | — | — | — | 5.546 |
| download-many | 1 KiB | 20,000 | 3,408,897 | 3,329.00 | — | — | — | — |
| upload | 4 KiB | 20,000 | 126,327 | 493.46 | 0.101 | 0.242 | 0.389 | 18.420 |
| download | 4 KiB | 20,000 | 182,149 | 711.52 | 0.068 | 0.172 | 0.241 | — |
| upload-many | 4 KiB | 20,000 | 387,075 | 1,512.01 | — | — | — | 15.586 |
| download-many | 4 KiB | 20,000 | 1,266,929 | 4,948.94 | — | — | — | — |
| upload | 16 KiB | 20,000 | 69,291 | 1,082.68 | 0.174 | 0.452 | 0.713 | 32.506 |
| download | 16 KiB | 20,000 | 133,060 | 2,079.07 | 0.099 | 0.222 | 0.306 | — |
| upload-many | 16 KiB | 20,000 | 98,364 | 1,536.93 | — | — | — | 12.833 |
| download-many | 16 KiB | 20,000 | 308,484 | 4,820.07 | — | — | — | — |
| upload | 64 KiB | 16,384 | 26,537 | 1,658.55 | 0.531 | 1.010 | 1.942 | 80.255 |
| download | 64 KiB | 16,384 | 69,992 | 4,374.48 | 0.212 | 0.366 | 0.459 | — |
| upload-many | 64 KiB | 16,384 | 22,129 | 1,383.06 | — | — | — | 48.218 |
| download-many | 64 KiB | 16,384 | 78,585 | 4,911.54 | — | — | — | — |
| upload | 256 KiB | 4,096 | 9,221 | 2,305.13 | 1.578 | 2.715 | 4.669 | 103.336 |
| download | 256 KiB | 4,096 | 21,762 | 5,440.47 | 0.656 | 1.256 | 2.019 | — |
| upload-many | 256 KiB | 4,096 | 8,416 | 2,104.08 | — | — | — | 34.214 |
| download-many | 256 KiB | 4,096 | 20,076 | 5,019.08 | — | — | — | — |
| upload | 1 MiB | 1,024 | 2,317 | 2,316.80 | 6.627 | 9.250 | 11.006 | 2.720 |
| download | 1 MiB | 1,024 | 4,655 | 4,655.46 | 3.112 | 5.528 | 7.700 | — |
| upload-many | 1 MiB | 1,024 | 2,643 | 2,643.31 | — | — | — | 2.751 |
| download-many | 1 MiB | 1,024 | 4,822 | 4,821.71 | — | — | — | — |
| upload | 4 MiB | 256 | 965 | 3,858.35 | 14.179 | 24.789 | 33.073 | 2.741 |
| download | 4 MiB | 256 | 1,254 | 5,014.00 | 12.360 | 17.654 | 20.168 | — |
| upload-many | 4 MiB | 256 | 978 | 3,913.68 | — | — | — | 2.975 |
| download-many | 4 MiB | 256 | 1,256 | 5,021.99 | — | — | — | — |
| upload | 16 MiB | 64 | 243 | 3,885.20 | 61.489 | 73.115 | 77.356 | 2.632 |
| download | 16 MiB | 64 | 299 | 4,777.39 | 52.428 | 67.563 | 74.911 | — |
| upload-many | 16 MiB | 64 | 239 | 3,828.02 | — | — | — | 2.714 |
| download-many | 16 MiB | 64 | 292 | 4,666.50 | — | — | — | — |
| head | — | 20,000 | 248,178 | — | 0.043 | 0.131 | 0.200 | — |
| list | — | 20,000 | 86,340 | — | 0.148 | 0.371 | 0.550 | — |
| rename | — | 20,000 | 165,137 | — | 0.079 | 0.210 | 0.323 | 8.559 |
| delete | — | 20,000 | 230,234 | — | 0.048 | 0.148 | 0.211 | 3.790 |
| append | 1 KiB | 20,000 | 122,129 | 119.27 | 0.107 | 0.278 | 0.504 | 10.484 |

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
| upload | 1 KiB | 500,000 | 137,938 | 134.71 | 0.076 | 0.204 | 0.329 | 21.363 |
| download | 1 KiB | 500,000 | 200,598 | 195.90 | 0.055 | 0.172 | 0.273 | — |
| upload-many | 1 KiB | 500,000 | 858,245 | 838.13 | — | — | — | 18.311 |
| download-many | 1 KiB | 500,000 | 2,467,850 | 2,410.01 | — | — | — | — |
| upload | 4 KiB | 500,000 | 98,784 | 385.87 | 0.114 | 0.275 | 0.439 | 25.579 |
| download | 4 KiB | 500,000 | 171,146 | 668.54 | 0.069 | 0.186 | 0.295 | — |
| upload-many | 4 KiB | 500,000 | 410,445 | 1,603.30 | — | — | — | 51.923 |
| download-many | 4 KiB | 500,000 | 1,103,151 | 4,309.18 | — | — | — | — |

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
| 64 KiB | 1,447.80 | 1,301.26 | 4,678.62 | 3.755 | 79.648 |
| 65 KiB | 1,643.77 | 1,307.52 | 4,617.25 | 2.186 | 112.274 |
| 128 KiB | 2,151.88 | 1,745.67 | 5,316.15 | 2.901 | 140.609 |
| 256 KiB | 2,136.96 | 1,799.41 | 5,518.75 | 10.689 | 111.994 |
| 512 KiB | 2,038.70 | 1,619.03 | 4,820.62 | 20.062 | 126.100 |
| 513 KiB | 1,331.98 | 1,326.88 | 4,775.13 | 9.775 | 2.796 |
| 1,024 KiB | 2,252.48 | 2,240.23 | 4,954.64 | 11.936 | 2.691 |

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
