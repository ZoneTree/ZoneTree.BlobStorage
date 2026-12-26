using System.Diagnostics;
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;

sealed class Benchmark(ZoneTreeBlobClient client, Process process, Process daemon, Options options, string revision, TextWriter csv)
{
  const int MiB = 1024 * 1024;
  int round;
  double clientPeak;
  double serverPeak;
  int Concurrency => options.Workload == "raw" ? 1 : options.Concurrency;

  internal async Task RunAsync(int number)
  {
    round = number;
    Console.WriteLine($"\nRound {round}/{options.Rounds}");
    Console.WriteLine("Operation          KiB   Workers     Count    Seconds       Ops/s     MiB/s    p50 ms    p95 ms    p99 ms   Sync ms  Client peak MiB  Server peak MiB");
    if (options.Workload == "raw")
      foreach (var size in options.SizesKiB)
      {
        await RawAsync(size * 1024, grouped: false);
        await RawAsync(size * 1024, grouped: true);
      }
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

  // The runner sets TMPDIR to its private directory on the daemon's filesystem.
  async Task RawAsync(int size, bool grouped)
  {
    var count = (int)Math.Min(options.Operations, (long)options.MiB * MiB / size);
    var payload = new byte[size];
    new Random(42).NextBytes(payload);
    using var file = File.OpenHandle(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
        FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
    long offset = 0;
    await MeasureAsync(grouped ? "raw-16" : "raw", count, size, true, i =>
    {
      RandomAccess.Write(file, payload, offset);
      offset += size;
      if (grouped && (i + 1) % 16 == 0)
        RandomAccess.FlushToDisk(file);
      return Task.CompletedTask;
    }, file);
  }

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
    // Each worker uploads new names as one call. Its blobs share requests, so they have no latency of their own.
    var manyNames = Names("many", names.Length);
    await MeasureAsync("upload-many", count, size, true, null, many: async indices =>
    {
      var expected = indices.Select(i => manyNames[i]).ToArray();
      var stored = await files.UploadManyAsync(expected.Select(name => new BlobUploadContent(name, payload)));
      if (stored.Count != expected.Length)
        throw new InvalidDataException("Incomplete batch.");
      for (var i = 0; i < expected.Length; ++i)
        if (stored[i].Name != expected[i] || stored[i].Size != size)
          throw new InvalidDataException("Unexpected blob in a batch.");
    });
    // Each worker reads its share of the names as one enumeration. Its blobs share replies, so they have no latency of their own.
    await MeasureAsync("download-many", count, size, false, null, many: async indices =>
    {
      var expected = indices.Select(i => names[i]).ToArray();
      var read = 0;
      await foreach (var (name, opened) in files.DownloadManyAsync(expected))
      {
        if (name != expected[read++])
          throw new InvalidDataException("Unexpected blob in a batch.");
        await using var download = opened;
        await download.Content.CopyToAsync(Stream.Null);
        if (download.Content.Position != size)
          throw new InvalidDataException("Incomplete download.");
      }
      if (read != expected.Length)
        throw new InvalidDataException("Incomplete batch.");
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
  // With many, a worker hands all its indices to one operation instead.
  async Task<double> RunWorkersAsync(int count, Func<int, Task> operation, long[] samples = null, int offset = 0,
      Func<IEnumerable<int>, Task> many = null)
  {
    var workers = Math.Min(Concurrency, count);
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task WorkAsync(int worker)
    {
      await start.Task;
      if (many != null)
      {
        await many(Enumerable.Range(0, (count - worker + workers - 1) / workers).Select(i => offset + worker + i * workers));
        return;
      }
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

  async Task MeasureAsync(string name, int count, int size, bool writes, Func<int, Task> operation,
      Microsoft.Win32.SafeHandles.SafeFileHandle file = null, Func<IEnumerable<int>, Task> many = null)
  {
    Task SyncAsync()
    {
      if (file == null)
        return client.SyncWalAsync();
      RandomAccess.FlushToDisk(file);
      return Task.CompletedTask;
    }

    await RunWorkersAsync(Warmup(count, size), operation, offset: count, many: many);
    if (writes)
      await SyncAsync();

    var samples = new long[count];
    process.Refresh();
    daemon.Refresh();
    var clientBefore = process.TotalProcessorTime;
    var serverBefore = daemon.TotalProcessorTime;
    var seconds = await RunWorkersAsync(count, operation, samples, many: many);
    process.Refresh();
    daemon.Refresh();
    var clientCpu = (process.TotalProcessorTime - clientBefore).TotalSeconds / seconds;
    var serverCpu = (daemon.TotalProcessorTime - serverBefore).TotalSeconds / seconds;
    var sync = "";
    if (writes)
    {
      var start = Stopwatch.GetTimestamp();
      await SyncAsync();
      sync = Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("F3");
    }

    process.Refresh();
    daemon.Refresh();
    // Linux RSS counters are approximate and the reported high-water mark
    // can fluctuate slightly. Keep the highest value observed since startup.
    var clientRss = process.WorkingSet64 / (double)MiB;
    var serverRss = daemon.WorkingSet64 / (double)MiB;
    clientPeak = Math.Max(clientPeak, Math.Max(clientRss, process.PeakWorkingSet64 / (double)MiB));
    serverPeak = Math.Max(serverPeak, Math.Max(serverRss, daemon.PeakWorkingSet64 / (double)MiB));
    Array.Sort(samples);
    string Percentile(int p, string format) =>
        many != null ? "" : (samples[(int)(((long)count * p - 1) / 100)] * 1000.0 / Stopwatch.Frequency).ToString(format);
    var workers = Math.Min(count, Concurrency);
    var rate = count / seconds;
    var bandwidth = size == 0 ? "" : (rate * size / MiB).ToString("F2");
    Console.WriteLine($"{name,-14} {size / 1024,7} {workers,9} {count,9} {seconds,10:F3} {rate,11:F0} {bandwidth,9} {Percentile(50, "F3"),9} {Percentile(95, "F3"),9} {Percentile(99, "F3"),9} {sync,9} {clientPeak,16:F1} {serverPeak,16:F1}");
    csv.WriteLine($"{revision},{round},{name},{size},{workers},{count},{seconds:F6},{rate:F2},{bandwidth},{Percentile(50, "F4")},{Percentile(95, "F4")},{Percentile(99, "F4")},{sync}," +
        $"{clientCpu:F2},{serverCpu:F2},{clientRss:F1},{serverRss:F1},{clientPeak:F1},{serverPeak:F1}");
  }
}
