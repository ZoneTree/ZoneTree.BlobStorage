# Metrics

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Client guide](client.md) · [Daemon guide](ztblobd.md) · [Storage and recovery](storage.md) · [Backup and restore](backup.md)

The server reports requests, latency, connections, storage, disk flushes,
maintenance and backups in two forms.

| Form | Where | Use it with |
| --- | --- | --- |
| Prometheus text | `ztblobd` at `/metrics`, or `server.WriteMetrics` in an embedded host | Prometheus and any agent that scrapes its text format, such as the OpenTelemetry Collector |
| .NET meter | Embedded host, meter `ZoneTree.BlobStorage.Server` | OpenTelemetry for .NET, `MeterListener` |

Both report the same metrics from the same counts. Counters start at zero when
the server starts. Collecting takes no locks on blob operations and reads no
records.

## Collect from ztblobd

The daemon serves metrics only when you set an address. Add it to
`ztblobd.json` and restart. The port has no default.

```json
{
  "MetricsListen": "127.0.0.1:9780"
}
```

```sh
curl http://127.0.0.1:9780/metrics
```

For an installed service, edit the `ztblobd.json` in its data root and run
`ztblobd restart --name media`. Give each instance its own address.

| Setting | Flag | Environment variable | Meaning |
| --- | --- | --- | --- |
| `MetricsListen` | `--metrics-listen` | `ZTBLOBD_METRICS_LISTEN` | `host:port` or `unix:<path>`. Empty or absent turns the endpoint off. |
| `MetricsTokenFile` | `--metrics-token-file` | `ZTBLOBD_METRICS_TOKEN_FILE` | File with a bearer token on one line. Requests without the token get status 401. |
| `MetricsContainers` | `--metrics-containers` | `ZTBLOBD_METRICS_CONTAINERS` | Report [each container](#containers) too. Default `false`. |

Relative paths resolve under the data root. The daemon reads the token when it
starts, so restart it after changing the file. It opens the metrics address
itself, also when systemd passes the blob listeners through socket activation.

On loopback and Unix sockets the endpoint uses plain HTTP and the token is
optional. Without a token, every local user can read a loopback endpoint.
The metrics hold no blob names or logins. They name containers only if you set
`MetricsContainers`.

### Collect over the network

Any other address requires TLS and a token. The daemon refuses to start without
them. The endpoint uses the [server certificate](ztblobd.md#tls) of the blob
listeners and asks for no client certificate.

```sh
(umask 077 && openssl rand -hex 32 > /etc/ztblobd/metrics.token)
```

The service account must be able to read the file.

```json
{
  "Listen": ["0.0.0.0:7800"],
  "Certificate": "/etc/ztblobd/server.pem",
  "PrivateKey": "/etc/ztblobd/server.key",
  "MetricsListen": "0.0.0.0:9780",
  "MetricsTokenFile": "/etc/ztblobd/metrics.token"
}
```

### Prometheus

```yaml
scrape_configs:
  - job_name: ztblobd
    scheme: https
    authorization:
      credentials_file: /etc/prometheus/ztblobd.token
    tls_config:
      ca_file: /etc/prometheus/ztblobd-ca.pem
    static_configs:
      - targets: ["blobs.example.com:9780"]
```

For a loopback address, keep only `job_name` and `static_configs`.

## Collect from an embedded host

### OpenTelemetry

Add the server's meter to your provider. This example needs the package
`OpenTelemetry.Exporter.OpenTelemetryProtocol`.

```csharp
using OpenTelemetry;
using OpenTelemetry.Metrics;
using ZoneTree.BlobStorage.Server;

using var provider = Sdk.CreateMeterProviderBuilder()
    .AddMeter(ZoneTreeBlobServer.MeterName)
    .AddOtlpExporter()
    .Build();
```

Create the provider before the server to include the first requests in the
histograms. Each server in a process has its own meter with that name, and the
meter's `Scope` is the server. The transport library reports its own metrics
under the meter `PureGate.Socket`, for all its connections in the process.

### Prometheus text

`WriteMetrics` writes the same text as the daemon, without the `process_*` and
`dotnet_*` metrics. Serve it from the web server your application already has,
under your own access rules.

```csharp
app.MapGet("/metrics", async (HttpContext context) =>
{
    context.Response.ContentType = ZoneTreeBlobServer.MetricsContentType;
    server.WriteMetrics(context.Response.BodyWriter);
    await context.Response.BodyWriter.FlushAsync();
});
```

Set `ZoneTreeBlobServerOptions.ContainerMetrics` to report each container.
`WriteMetrics` throws `ObjectDisposedException` once the server closes.

## Reference

The tables give the Prometheus names. The meter's names use dots and leave out
the unit and `_total`: `ztblob_uploaded_bytes_total` is `ztblob.uploaded` with
the unit `By`, and `ztblob_request_duration_seconds` is
`ztblob.request.duration` with the unit `s`. Names that end in `_total` are
counters. The rest are gauges unless noted.

### Requests and connections

| Metric | Labels | Meaning |
| --- | --- | --- |
| `ztblob_requests_total` | `operation`, `result` | Requests and download streams that ended. |
| `ztblob_request_duration_seconds` | `operation` | Histogram of the requests that succeeded. A stream lasts until its reader has it all. |
| `ztblob_requests_active` | | Requests, streams and leased downloads in progress on open connections. |
| `ztblob_connections_active` | | Open connections that logged in. |
| `ztblob_connections_opened_total` | | Connections that logged in. |
| `ztblob_connections_refused_total` | `reason` | Connections that ended before they logged in: `login`, `limit`, `tls`, `timeout`, `closed` or `other`. |
| `ztblob_draining` | | 1 while the server [drains](ztblobd.md#graceful-drain). |
| `ztblob_build_info` | `version` | Always 1. |

An operation appears after its first request. Its name is that of the protocol
request, such as `blob.put`, `blob.download`, `blob.head` or `blob.list`. One
client call can send several requests: a large download sends `blob.download`
and then reads its data with `blob.extent.read`.

| `result` | Meaning |
| --- | --- |
| `ok` | The request succeeded. |
| `handler_failed` | The server failed, for example because of a disk error. The log has the details. |
| `corrupt` | The blob or its record is damaged. |
| `blob_missing`, `container_missing`, `upload_missing`, `container_exists` | The name or ID does not exist, or already does. |
| `condition`, `quota` | A version condition did not hold, or a quota is used up. |
| `unauthorized` | The login lacks the permission. |
| `argument`, `invalid`, `payload_too_large`, `protocol_error`, `unsupported_operation` | The request is invalid. |
| `cancelled`, `connection_closed`, `timeout`, `overloaded` | The client left or cancelled, time ran out, or a limit was reached. |

### Transfers

| Metric | Meaning |
| --- | --- |
| `ztblob_blobs_uploaded_total`, `ztblob_uploaded_bytes_total` | Blobs and appends written, and their bytes. |
| `ztblob_blobs_downloaded_total`, `ztblob_downloaded_bytes_total` | Blobs and ranges downloaded, and their bytes. |
| `ztblob_blobs_deleted_total` | Blobs deleted, including blobs and staged blobs that expired. |
| `ztblob_volumes_written_bytes_total`, `ztblob_volumes_read_bytes_total` | Volume I/O, including that of compaction. |

### Storage

| Metric | Labels | Meaning |
| --- | --- | --- |
| `ztblob_blobs`, `ztblob_blobs_size_bytes` | | Current and staged blobs, and their bytes. |
| `ztblob_versions`, `ztblob_versions_size_bytes` | | Earlier versions, and their bytes. |
| `ztblob_parts_size_bytes` | | Bytes of the parts of uploads that have not ended. |
| `ztblob_storage_size_bytes` | | Bytes that volumes and inline blobs take on disk. |
| `ztblob_storage_reclaimable_bytes` | | Volume bytes that nothing uses. Compaction frees them. |
| `ztblob_disk_free_bytes`, `ztblob_disk_size_bytes` | | File system of the data directory. |
| `ztblob_containers` | | Containers. |
| `ztblob_containers_halted` | | Containers that take no writes until a restart, because a [metadata write](storage.md#key-layout-and-recovery) had an uncertain outcome. |
| `ztblob_containers_unavailable` | | Containers that startup could not open. |
| `ztblob_records_damaged` | | [Damaged records](storage.md#damaged-records) found since startup and not yet deleted or overwritten. |
| `ztblob_flush_duration_seconds` | `target` | Histogram of disk flushes of the `journal` and of `volume` files. |
| `ztblob_flush_failures_total` | `target` | Flushes that the disk failed. |

### Metadata, maintenance and backups

| Metric | Labels | Meaning |
| --- | --- | --- |
| `ztblob_metadata_records` | `segment` | Records in `memory`, `disk` and `bottom` segments. |
| `ztblob_metadata_segments` | `segment` | Segments that are `frozen` in memory until a merge, or at the `bottom`. |
| `ztblob_metadata_merging` | | 1 while a merge runs. |
| `ztblob_maintenance_rounds_total` | | Maintenance rounds completed: at least one per `CompactionInterval`, plus sweeps and manual volume compactions. |
| `ztblob_maintenance_failures_total` | | Containers whose maintenance failed in a round. |
| `ztblob_compaction_volumes_total`, `ztblob_compaction_moved_bytes_total` | | Volumes emptied for deletion, and the bytes copied to do so. |
| `ztblob_expired_total` | `kind` | Deleted because of age or number: `stage`, `blob`, `version` or `upload`. |
| `ztblob_backups_total` | `result` | [Backups](backup.md): `ok` or `failed`. |
| `ztblob_backup_sent_bytes_total` | | Bytes that backups sent to their location. |
| `ztblob_backup_last_duration_seconds` | | How long the last completed backup took, in whole seconds. Absent until one completes. |
| `ztblob_backup_last_success_timestamp_seconds` | | Time of the last completed backup, also after a restart. Absent without one. |
| `ztblob_backup_last_pulled_timestamp_seconds` | | When a client last completed a backup it [pulled](backup.md#pull-backups-to-your-own-machine) from this server, also after a restart. Absent without one. |
| `ztblob_pulls_total` | `location`, `result` | Scheduled pulls of other servers by this one: `ok` or `failed`. Absent without any. |
| `ztblob_pull_last_success_timestamp_seconds` | `location` | Time of the last completed pull, also after a restart. Absent without one. |

### Containers

With container metrics on, each container adds up to 13 series labeled
`container`. Leave them off if you have many thousands of containers, or if
container names must stay out of your monitoring system. The totals above
always include every container.

| Metric | Meaning |
| --- | --- |
| `ztblob_container_blobs`, `ztblob_container_blobs_size_bytes` | Current and staged blobs, and their bytes. |
| `ztblob_container_versions`, `ztblob_container_versions_size_bytes` | Earlier versions, and their bytes. |
| `ztblob_container_parts_size_bytes` | Bytes of the parts of uploads that have not ended. |
| `ztblob_container_storage_size_bytes` | Bytes the container takes on disk. |
| `ztblob_container_quota_blobs`, `ztblob_container_quota_size_bytes` | The quota. Absent without a limit. |
| `ztblob_container_blobs_uploaded_total`, `ztblob_container_uploaded_bytes_total` | Blobs and appends written, and their bytes. |
| `ztblob_container_blobs_downloaded_total`, `ztblob_container_downloaded_bytes_total` | Blobs and ranges downloaded, and their bytes. |
| `ztblob_container_blobs_deleted_total` | Blobs deleted, including those that expired. |

### Process

Only `ztblobd` reports these.

| Metric | Meaning |
| --- | --- |
| `process_cpu_seconds_total` | User and system CPU time. |
| `process_resident_memory_bytes`, `dotnet_total_memory_bytes` | Memory in RAM, and memory of managed objects. |
| `process_open_fds`, `process_max_fds` | Open file descriptors, and their limit. On Linux only. |
| `process_open_handles` | Open handles. On Windows only. |
| `process_start_time_seconds` | Start time in seconds since 1970. |

## Suggested alerts

Adjust the limits and times to your own load and backup schedule. With hourly
backups, `BlobBackupOld` can fire after a few hours.

```yaml
groups:
  - name: ztblobd
    rules:
      - alert: BlobServerDown
        expr: up{job="ztblobd"} == 0
        for: 2m
      - alert: BlobDiskFilling
        expr: ztblob_disk_free_bytes / ztblob_disk_size_bytes < 0.1
        for: 10m
      - alert: BlobRequestsFailing
        expr: sum by (instance) (rate(ztblob_requests_total{result=~"handler_failed|corrupt"}[5m])) > 0
        for: 5m
      - alert: BlobFlushFailed
        expr: increase(ztblob_flush_failures_total[15m]) > 0
      - alert: BlobContainerNeedsAttention
        expr: ztblob_containers_halted + ztblob_containers_unavailable > 0
      - alert: BlobRecordsDamaged
        expr: ztblob_records_damaged > 0
      - alert: BlobMaintenanceStopped
        expr: increase(ztblob_maintenance_rounds_total[1h]) == 0
        for: 1h
      - alert: BlobBackupOld
        expr: time() - ztblob_backup_last_success_timestamp_seconds > 2 * 86400
      - alert: BlobBackupMissing
        expr: ztblob_build_info unless on (instance) ztblob_backup_last_success_timestamp_seconds
        for: 1d
```

If another machine pulls the backups, use
`ztblob_backup_last_pulled_timestamp_seconds` in the last two rules.

These queries are a starting point for a dashboard.

```promql
# Requests per second, by operation
sum by (operation) (rate(ztblob_requests_total[5m]))

# 99th percentile latency, by operation
histogram_quantile(0.99, sum by (operation, le) (rate(ztblob_request_duration_seconds_bucket[5m])))

# Part of a container's byte quota in use
(ztblob_container_blobs_size_bytes + ztblob_container_versions_size_bytes + ztblob_container_parts_size_bytes)
  / ztblob_container_quota_size_bytes
```
