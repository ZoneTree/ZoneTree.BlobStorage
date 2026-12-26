using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using ZoneTree.BlobStorage;
using ZoneTree.BlobStorage.Client;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
try
{
  if (RuntimeFeature.IsDynamicCodeSupported || args.Length < 4)
    throw new ArgumentException("Run scripts/benchmark.sh to publish both Native AOT executables.");
  var options = Options.Parse(args[4..]);
  var revision = args[2];
  var path = options.Output ?? Path.Combine(args[3], $"results-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.csv");
  using var results = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { AutoFlush = true };
  using var daemon = Process.GetProcessById(int.Parse(args[1]));
  using var process = Process.GetCurrentProcess();
  await using var client = await ZoneTreeBlobClient.ConnectAsync(new()
  {
    UserName = "admin", Password = Environment.GetEnvironmentVariable("BENCH_PASSWORD"), Port = int.Parse(args[0])
  });
  if (options.Workload == "raw")
    Console.WriteLine("Sequential file writes in the daemon data filesystem, one worker, final sync or sync every 16 writes");
  else
    Console.WriteLine($"TCP loopback, one connection, {options.Concurrency} workers, Normal durability, {Environment.ProcessorCount} logical CPUs");
  Console.WriteLine($"CSV  {path}");
  results.WriteLine("revision,round,operation,bytes,workers,operations,seconds,ops_per_sec,mib_per_sec,p50_ms,p95_ms,p99_ms,sync_ms,client_cpu_cores,server_cpu_cores,client_rss_mib,server_rss_mib,client_peak_rss_mib,server_peak_rss_mib");
  var run = new Benchmark(client, process, daemon, options, revision, results);
  for (var round = 1; round <= options.Rounds; round++)
    await run.RunAsync(round);
  return 0;
}
catch (Exception error)
{
  Console.Error.WriteLine($"Benchmark failed. {error.Message}");
  return 1;
}

sealed record Options
{
  internal string Workload = "all";
  internal int Concurrency = 16;
  internal int Operations = 20000;
  internal int MiB = 512;
  internal int[] SizesKiB = [1, 4, 64, 1024, 4096];
  internal int Rounds = 1;
  internal string Output;

  internal static Options Parse(string[] args)
  {
    var options = new Options();
    for (var i = 0; i < args.Length; i += 2)
    {
      var flag = args[i];
      if (i + 1 == args.Length)
        throw new ArgumentException($"Missing value for {flag}.");
      var value = args[i + 1];
      int Number(string text, int max) => int.TryParse(text, out var number) && number >= 1 && number <= max
          ? number : throw new ArgumentException($"{flag} expects an integer from 1 to {max}.");
      switch (flag)
      {
        case "--workload" when value is "all" or "transfer" or "metadata" or "append" or "raw": options.Workload = value; break;
        case "--concurrency": options.Concurrency = Number(value, 1024); break;
        case "--operations": options.Operations = Number(value, 10_000_000); break;
        case "--mib": options.MiB = Number(value, 1_048_576); break;
        case "--sizes-kib": options.SizesKiB = value.Split(',').Select(s => Number(s, 1_048_576)).Distinct().ToArray(); break;
        case "--rounds": options.Rounds = Number(value, 100); break;
        case "--output": options.Output = value; break;
        default: throw new ArgumentException($"Invalid option or value '{flag} {value}'. See scripts/benchmark.sh --help.");
      }
    }
    if (options.Workload is "all" or "transfer" or "raw" && options.SizesKiB.Max() > options.MiB * 1024)
      throw new ArgumentException("Increase --mib to hold at least one blob of the largest requested size.");
    return options;
  }
}
