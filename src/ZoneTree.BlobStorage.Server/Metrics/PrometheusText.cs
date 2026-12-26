using System.Buffers;
using System.Globalization;
using System.Text;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Writes the Prometheus text exposition format, version 0.0.4.</summary>
internal sealed class PrometheusText(IBufferWriter<byte> output)
{
  readonly StringBuilder text = new();

  /// <summary>The name Prometheus knows a metric by, as OpenTelemetry's exporters derive it from the instrument's.</summary>
  internal static string NameOf(string instrument, string unit, bool counts) => instrument.Replace('.', '_') + unit switch
  {
    "By" => "_bytes",
    "s" => "_seconds",
    _ => null
  } + (counts ? "_total" : null);

  /// <summary>Starts a metric. All its samples follow.</summary>
  internal void Family(string name, string type, string help)
      => text.Append("# HELP ").Append(name).Append(' ').Append(help.Replace(@"\", @"\\").Replace("\n", @"\n")).Append('\n')
          .Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');

  internal void Sample(string name, long value, params ReadOnlySpan<KeyValuePair<string, object>> labels)
      => Name(name, labels).Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');

  internal void Sample(string name, double value, params ReadOnlySpan<KeyValuePair<string, object>> labels)
      => Name(name, labels).Append(Number(value)).Append('\n');

  internal void Histogram(string name, LatencyHistogram histogram, KeyValuePair<string, object> label)
  {
    var (counts, seconds) = histogram.Read();
    long total = 0;
    for (var i = 0; i < counts.Length; ++i)
      Sample(name + "_bucket", total += counts[i], label,
          new("le", i < LatencyHistogram.Bounds.Length ? Number(LatencyHistogram.Bounds[i]) : "+Inf"));
    Sample(name + "_sum", seconds, label);
    Sample(name + "_count", total, label);
  }

  /// <summary>Hands what was written to the output.</summary>
  internal void Flush()
  {
    Encoding.UTF8.GetBytes(text.ToString(), output);
    text.Clear();
  }

  static string Number(double value) => value.ToString("0.################", CultureInfo.InvariantCulture);

  StringBuilder Name(string name, ReadOnlySpan<KeyValuePair<string, object>> labels)
  {
    text.Append(name);
    var separator = '{';
    foreach (var (key, value) in labels)
    {
      text.Append(separator).Append(key).Append("=\"");
      foreach (var c in value?.ToString() ?? string.Empty)
        _ = c switch
        {
          '\\' => text.Append(@"\\"),
          '"' => text.Append("\\\""),
          '\n' => text.Append(@"\n"),
          _ => text.Append(c)
        };
      text.Append('"');
      separator = ',';
    }
    if (labels.Length != 0)
      text.Append('}');
    return text.Append(' ');
  }
}
