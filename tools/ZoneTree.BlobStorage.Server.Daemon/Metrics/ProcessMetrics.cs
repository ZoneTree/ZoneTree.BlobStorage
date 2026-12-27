using System.Buffers;
using System.Diagnostics;
using System.Globalization;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>The resources of the daemon's process, under the names that Prometheus client libraries share.</summary>
static class ProcessMetrics
{
  static readonly double Started = new DateTimeOffset(Process.GetCurrentProcess().StartTime).ToUnixTimeMilliseconds() / 1000.0;

  internal static void Write(IBufferWriter<byte> output)
  {
    var text = new PrometheusText(output);
    text.Family("process_cpu_seconds_total", "counter", "User and system CPU time the process used, in seconds.");
    text.Sample("process_cpu_seconds_total", Environment.CpuUsage.TotalTime.TotalSeconds);
    text.Family("process_resident_memory_bytes", "gauge", "Memory of the process that is in RAM, in bytes.");
    text.Sample("process_resident_memory_bytes", Environment.WorkingSet);
    text.Family("process_start_time_seconds", "gauge", "When the process started, in seconds since 1970.");
    text.Sample("process_start_time_seconds", Started);
    text.Family("dotnet_total_memory_bytes", "gauge", "Memory that managed objects take, in bytes.");
    text.Sample("dotnet_total_memory_bytes", GC.GetTotalMemory(forceFullCollection: false));
    if (OperatingSystem.IsWindows())
    {
      using var process = Process.GetCurrentProcess();
      text.Family("process_open_handles", "gauge", "Handles the process has open.");
      text.Sample("process_open_handles", process.HandleCount);
    }
    else if (Read(static () => Directory.EnumerateFileSystemEntries("/proc/self/fd").LongCount()) is { } open)
    {
      text.Family("process_open_fds", "gauge", "File descriptors the process has open.");
      text.Sample("process_open_fds", open);
    }
    if (OperatingSystem.IsLinux() && Read(DescriptorLimit) is { } limit)
    {
      text.Family("process_max_fds", "gauge", "File descriptors the process may have open.");
      text.Sample("process_max_fds", limit);
    }
    text.Flush();
  }

  // "Max open files            1024                 524288               files", where the first is the limit in force.
  static long? DescriptorLimit()
  {
    const string name = "Max open files";
    var line = File.ReadLines("/proc/self/limits").FirstOrDefault(static line => line.StartsWith(name, StringComparison.Ordinal));
    var value = line?[name.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? limit : null;
  }

  static long? Read(Func<long?> value)
  {
    try { return value(); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
  }
}
