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

[Revision 9f2c4a7](https://github.com/ZoneTree/ZoneTree.BlobStorage/commit/9f2c4a71db7240c1054082ed21c650b07e83b323)
ran on an Intel Core Ultra 7 265KF with 20 logical CPUs, 62 GiB available to
Linux, a Samsung 9100 PRO 1 TB NVMe drive with ext4, kernel 7.3.0-15-generic
and SDK 11.0.101. Both processes shared the machine. Sixteen workers shared
one authenticated TCP connection on IPv4 loopback without TLS.

Each column shows the median of three per-round measurements. Latencies are
in milliseconds per operation. **Sync** is one additional `SyncWalAsync()`
after the entire write batch, timed separately. The daemon used default
[Normal durability](storage.md). Volume writes include flushing the payload
before publishing its reference. Recent WAL entries can be lost on power
failure before sync. Downloads read just-uploaded data with warm caches.

## Full suite

```sh
./scripts/benchmark.sh --rounds 3 --sizes-kib 1,4,64,1024,4096,16384 --mib 1024
```

[Raw CSV from all three rounds](benchmarks/native-aot-linux-x64.csv)

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 20,000 | 104,600 | 102.15 | 0.059 | 0.187 | 0.418 | 13.599 |
| download | 1 KiB | 20,000 | 245,473 | 239.72 | 0.048 | 0.140 | 0.209 | — |
| upload | 4 KiB | 20,000 | 140,841 | 550.16 | 0.092 | 0.227 | 0.492 | 23.457 |
| download | 4 KiB | 20,000 | 189,840 | 741.56 | 0.068 | 0.158 | 0.227 | — |
| upload | 64 KiB | 16,384 | 4,447 | 277.93 | 3.512 | 3.970 | 4.610 | 3.002 |
| download | 64 KiB | 16,384 | 35,823 | 2,238.93 | 0.408 | 0.762 | 1.089 | — |
| upload | 1 MiB | 1,024 | 860 | 859.71 | 9.379 | 60.217 | 90.769 | 2.743 |
| download | 1 MiB | 1,024 | 1,948 | 1,947.69 | 3.570 | 51.028 | 61.116 | — |
| upload | 4 MiB | 256 | 246 | 983.56 | 40.961 | 133.304 | 146.704 | 2.852 |
| download | 4 MiB | 256 | 399 | 1,596.93 | 25.532 | 72.727 | 76.295 | — |
| upload | 16 MiB | 64 | 63 | 1,006.00 | 225.746 | 259.342 | 366.805 | 3.377 |
| download | 16 MiB | 64 | 146 | 2,328.69 | 105.485 | 148.987 | 178.551 | — |
| head | — | 20,000 | 272,656 | — | 0.040 | 0.129 | 0.180 | — |
| list | — | 20,000 | 94,952 | — | 0.128 | 0.350 | 0.543 | — |
| rename | — | 20,000 | 179,845 | — | 0.066 | 0.195 | 0.357 | 12.781 |
| delete | — | 20,000 | 240,788 | — | 0.044 | 0.130 | 0.195 | 3.377 |
| append | 1 KiB | 20,000 | 5,190 | 5.07 | 3.032 | 3.580 | 4.045 | 5.493 |

This is a quick pass. Some rows finished in under 100 ms. For example,
1 KiB uploads ranged from 90,073 to 193,723 ops/s across the three rounds.
Use the longer run below for inline throughput. Each 16 MiB row has only
64 samples, so its p99 is the slowest request in that round. Increase
`--mib` for more large-object samples.

## Longer run for inline blobs

Use this workload for small-object changes. It measures 500,000 uploads
and 500,000 downloads per size per round, with a new daemon at the start
of the suite.

```sh
./scripts/benchmark.sh --workload transfer --rounds 3 --sizes-kib 1,4 --operations 500000 --mib 2048
```

[Raw CSV from all three rounds](benchmarks/inline-linux-x64.csv)

| Operation | Payload | Count/round | Ops/s | MiB/s | p50 ms | p95 ms | p99 ms | Sync ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| upload | 1 KiB | 500,000 | 185,064 | 180.73 | 0.061 | 0.171 | 0.299 | 15.327 |
| download | 1 KiB | 500,000 | 217,565 | 212.47 | 0.049 | 0.153 | 0.267 | — |
| upload | 4 KiB | 500,000 | 133,370 | 520.97 | 0.100 | 0.240 | 0.396 | 14.894 |
| download | 4 KiB | 500,000 | 149,077 | 582.33 | 0.066 | 0.193 | 0.375 | — |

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
  seconds, in logical cores. RSS is each process's resident memory sampled
  after the row. The CSV also records the source revision, round, worker
  count, operation count and elapsed time.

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
