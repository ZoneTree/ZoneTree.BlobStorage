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

[Revision d699674](https://github.com/ZoneTree/ZoneTree.BlobStorage/commit/d6996741ab3ed08199284a44fddc6578098d6f75)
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
| upload | 1 KiB | 20,000 | 194,602 | 190.04 | 0.060 | 0.173 | 0.399 | 5.972 |
| download | 1 KiB | 20,000 | 214,554 | 209.52 | 0.052 | 0.156 | 0.265 | — |
| upload | 4 KiB | 20,000 | 120,540 | 470.86 | 0.104 | 0.250 | 0.500 | 23.412 |
| download | 4 KiB | 20,000 | 173,032 | 675.90 | 0.073 | 0.181 | 0.265 | — |
| upload | 64 KiB | 16,384 | 3,113 | 194.56 | 5.063 | 5.708 | 7.206 | 2.771 |
| download | 64 KiB | 16,384 | 33,028 | 2,064.26 | 0.446 | 0.812 | 1.200 | — |
| upload | 1 MiB | 1,024 | 947 | 946.65 | 8.957 | 63.727 | 102.323 | 2.669 |
| download | 1 MiB | 1,024 | 1,354 | 1,354.40 | 3.577 | 49.603 | 53.244 | — |
| upload | 4 MiB | 256 | 253 | 1,013.10 | 43.598 | 148.766 | 153.957 | 2.772 |
| download | 4 MiB | 256 | 418 | 1,672.56 | 23.851 | 78.254 | 83.343 | — |
| upload | 16 MiB | 64 | 62 | 994.01 | 251.089 | 301.336 | 311.812 | 2.764 |
| download | 16 MiB | 64 | 124 | 1,976.38 | 121.930 | 155.909 | 215.218 | — |
| head | — | 20,000 | 250,526 | — | 0.042 | 0.132 | 0.197 | — |
| list | — | 20,000 | 90,379 | — | 0.144 | 0.344 | 0.601 | — |
| rename | — | 20,000 | 167,499 | — | 0.073 | 0.206 | 0.341 | 12.754 |
| delete | — | 20,000 | 230,728 | — | 0.048 | 0.144 | 0.215 | 3.240 |
| append | 1 KiB | 20,000 | 3,216 | 3.14 | 4.891 | 5.446 | 6.866 | 5.640 |

This is a quick pass. Some rows finished in under 100 ms. Each 16 MiB row
has only 64 samples, so its p99 is the slowest request in that round.
Increase `--mib` for more large-object samples.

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
| upload | 1 KiB | 500,000 | 180,548 | 176.32 | 0.065 | 0.178 | 0.303 | 21.029 |
| download | 1 KiB | 500,000 | 218,890 | 213.76 | 0.049 | 0.153 | 0.273 | — |
| upload | 4 KiB | 500,000 | 133,742 | 522.43 | 0.100 | 0.237 | 0.385 | 23.500 |
| download | 4 KiB | 500,000 | 142,254 | 555.68 | 0.066 | 0.193 | 0.360 | — |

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
