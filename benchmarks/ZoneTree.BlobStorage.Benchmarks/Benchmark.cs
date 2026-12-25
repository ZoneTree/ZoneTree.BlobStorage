using System.Diagnostics;
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;

sealed class Benchmark(ZoneTreeBlobClient client, Process process, Process daemon, Options options, string revision, TextWriter csv)
{
  const int MiB = 1024 * 1024;
  int round;

  internal async Task RunAsync(int number)
  {
    round = number;
    Console.WriteLine($"\nRound {round}/{options.Rounds}");
    Console.WriteLine("Operation      KiB   Workers     Count    Seconds       Ops/s     MiB/s    p50 ms    p95 ms    p99 ms   Sync ms");
    if (options.Workload is "all" or "transfer")
      foreach (var size in options.SizesKiB)
        await TransferAsync(size * 1024);
    if (options.Workload is "all" or "metadata")
      await MetadataAsync();
    if (options.Workload is "all" or "append")
      await AppendAsync();
  }

  static int Warmup(int count, int size) =>
      Math.Min(count, Math.Min(512, Math.Max(1, 32 * MiB / Math.Max(1, size))));

  static string[] Names(string prefix, int count) =>
      Enumerable.Range(0, count).Select(i => $"{prefix}/{i:D8}").ToArray();

  async Task TransferAsync(int size)
  {
    var count = (int)Math.Min(options.Operations, (long)options.MiB * MiB / size);
    var files = await client.CreateContainerAsync($"transfer-{round}-{size}");
    var payload = new byte[size];
    new Random(42).NextBytes(payload);
    var names = Names("blob", count + Warmup(count, size));
    await MeasureAsync("upload", count, size, true, async i =>
    {
      var stored = await files.UploadAsync(names[i], payload);
      if (stored.Size != size)
        throw new InvalidDataException("Unexpected upload size.");
    });
    await MeasureAsync("download", count, size, false, async i =>
    {
      await using var opened = await files.DownloadAsync(names[i]);
      // Reading through the last byte also runs the client's checksum verification.
      await opened.Content.CopyToAsync(Stream.Null);
      if (opened.Content.Position != size)
        throw new InvalidDataException("Incomplete download.");
    });
  }

  async Task MetadataAsync()
  {
    var files = await client.CreateContainerAsync($"metadata-{round}");
    var count = options.Operations;
    var keys = Names("original", count + Warmup(count, 0));
    var moved = Names("moved", keys.Length);
    await RunWorkersAsync(keys.Length, i => files.UploadAsync(keys[i], ReadOnlyMemory<byte>.Empty));
    await client.SyncWalAsync();
    await MeasureAsync("head", count, 0, false, i => files.GetPropertiesAsync(keys[i]));
    var page = new BlobListOptions { PageSize = Math.Min(100, keys.Length) };
    await MeasureAsync("list", count, 0, false, async _ =>
    {
      if ((await files.ListAsync(page)).Blobs.Count != page.PageSize)
        throw new InvalidDataException("Incomplete listing.");
    });
    await MeasureAsync("rename", count, 0, true, i => files.RenameAsync(keys[i], moved[i]));
    await MeasureAsync("delete", count, 0, true, async i =>
    {
      if (!await files.DeleteAsync(moved[i]))
        throw new InvalidDataException("Missing blob during delete.");
    });
  }

  async Task AppendAsync()
  {
    var files = await client.CreateContainerAsync($"append-{round}");
    var payload = new byte[1024];
    new Random(42).NextBytes(payload);
    // Each worker owns a log. Roll over before reaching the per-blob append limit.
    var width = Math.Min(options.Concurrency, options.Operations);
    var count = options.Operations + Warmup(options.Operations, payload.Length);
    var names = Names("log", width * (1 + (count - 1) / width / BlobLimits.MaximumAppends));
    await MeasureAsync("append", options.Operations, payload.Length, true, i =>
        files.AppendAsync(names[i % width + i / width / BlobLimits.MaximumAppends * width], payload));
  }

  // Closed-loop workers share one authenticated connection. All start behind
  // one gate and each records its own samples without a shared hot counter.
  async Task<double> RunWorkersAsync(int count, Func<int, Task> operation, long[] samples = null, int offset = 0)
  {
    var workers = Math.Min(options.Concurrency, count);
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task WorkAsync(int worker)
    {
      await start.Task;
      for (var index = worker; index < count; index += workers)
      {
        var before = Stopwatch.GetTimestamp();
        await operation(offset + index);
        if (samples != null)
          samples[index] = Stopwatch.GetTimestamp() - before;
      }
    }
    var all = Task.WhenAll(Enumerable.Range(0, workers).Select(WorkAsync));
    var begin = Stopwatch.GetTimestamp();
    start.SetResult();
    await all;
    return Stopwatch.GetElapsedTime(begin).TotalSeconds;
  }

  async Task MeasureAsync(string name, int count, int size, bool writes, Func<int, Task> operation)
  {
    await RunWorkersAsync(Warmup(count, size), operation, offset: count);
    if (writes)
      await client.SyncWalAsync();

    var samples = new long[count];
    process.Refresh();
    daemon.Refresh();
    var clientBefore = process.TotalProcessorTime;
    var serverBefore = daemon.TotalProcessorTime;
    var seconds = await RunWorkersAsync(count, operation, samples);
    process.Refresh();
    daemon.Refresh();
    var clientCpu = (process.TotalProcessorTime - clientBefore).TotalSeconds / seconds;
    var serverCpu = (daemon.TotalProcessorTime - serverBefore).TotalSeconds / seconds;
    var sync = "";
    if (writes)
    {
      var start = Stopwatch.GetTimestamp();
      await client.SyncWalAsync();
      sync = Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("F3");
    }

    Array.Sort(samples);
    double Percentile(int p) => samples[(count * p - 1) / 100] * 1000.0 / Stopwatch.Frequency;
    var workers = Math.Min(count, options.Concurrency);
    var rate = count / seconds;
    var bandwidth = size == 0 ? "" : (rate * size / MiB).ToString("F2");
    var p50 = Percentile(50);
    var p95 = Percentile(95);
    var p99 = Percentile(99);
    Console.WriteLine($"{name,-10} {size / 1024,7} {workers,9} {count,9} {seconds,10:F3} {rate,11:F0} {bandwidth,9} {p50,9:F3} {p95,9:F3} {p99,9:F3} {sync,9}");
    csv.WriteLine($"{revision},{round},{name},{size},{workers},{count},{seconds:F6},{rate:F2},{bandwidth},{p50:F4},{p95:F4},{p99:F4},{sync}," +
        $"{clientCpu:F2},{serverCpu:F2},{process.WorkingSet64 / (double)MiB:F1},{daemon.WorkingSet64 / (double)MiB:F1}");
  }
}
