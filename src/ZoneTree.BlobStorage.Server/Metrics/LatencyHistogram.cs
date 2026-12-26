using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Counts durations by size without a lock. A scrape reads the counts, and a listener of the meter gets each duration
/// as it is recorded.
/// </summary>
internal sealed class LatencyHistogram
{
  /// <summary>The largest duration of each bucket but the last, in seconds: from a read of a record to a large transfer.</summary>
  internal static readonly double[] Bounds =
      [0.00005, 0.0001, 0.00025, 0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];

  static readonly long[] Limits = [.. Bounds.Select(bound => (long)(bound * Stopwatch.Frequency))];

  readonly long[] counts = new long[Limits.Length + 1];
  long total;
  Histogram<double> listened;
  KeyValuePair<string, object> tag;

  /// <summary>Gives each duration to the listeners of an instrument too, under a tag.</summary>
  internal void Publish(Histogram<double> instrument, KeyValuePair<string, object> tagged)
  {
    tag = tagged;
    Volatile.Write(ref listened, instrument);
  }

  /// <summary>Records the time since a <see cref="Stopwatch"/> timestamp.</summary>
  internal void Record(long started)
  {
    var elapsed = Stopwatch.GetTimestamp() - started;
    var bucket = 0;
    while (bucket < Limits.Length && elapsed > Limits[bucket])
      ++bucket;
    Interlocked.Increment(ref counts[bucket]);
    Interlocked.Add(ref total, elapsed);
    if (Volatile.Read(ref listened) is { Enabled: true } instrument)
      instrument.Record((double)elapsed / Stopwatch.Frequency, tag);
  }

  /// <summary>The durations recorded.</summary>
  internal long Count
  {
    get
    {
      long count = 0;
      for (var i = 0; i < counts.Length; ++i)
        count += Interlocked.Read(ref counts[i]);
      return count;
    }
  }

  /// <summary>The count of each bucket, and the sum of the durations in seconds.</summary>
  internal (long[] Counts, double Seconds) Read()
  {
    var read = new long[counts.Length];
    for (var i = 0; i < read.Length; ++i)
      read[i] = Interlocked.Read(ref counts[i]);
    return (read, (double)Interlocked.Read(ref total) / Stopwatch.Frequency);
  }
}

/// <summary>The disk flushes of the metadata journal, or of all volumes together.</summary>
internal sealed class FlushCounts(string target)
{
  long failures;

  internal string Target => target;
  internal LatencyHistogram Durations { get; } = new();
  internal long Failures => Interlocked.Read(ref failures);
  internal void Failed() => Interlocked.Increment(ref failures);
}
