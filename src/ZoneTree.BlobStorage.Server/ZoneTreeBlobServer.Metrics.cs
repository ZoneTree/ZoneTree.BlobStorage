using System.Buffers;

namespace ZoneTree.BlobStorage.Server;

public sealed partial class ZoneTreeBlobServer
{
  /// <summary>
  /// Name of the <see cref="System.Diagnostics.Metrics.Meter"/> that reports the server's metrics, for OpenTelemetry or a
  /// <see cref="System.Diagnostics.Metrics.MeterListener"/>. Each server has its own meter, whose scope is the server.
  /// </summary>
  public const string MeterName = "ZoneTree.BlobStorage.Server";

  /// <summary>Content type of the text that <see cref="WriteMetrics"/> writes.</summary>
  public const string MetricsContentType = "text/plain; version=0.0.4; charset=utf-8";

  /// <summary>
  /// Writes the server's metrics as Prometheus text, for a host that serves them itself. They hold counts and sizes
  /// for the whole server. Container names appear only with <see cref="ZoneTreeBlobServerOptions.ContainerMetrics"/>.
  /// </summary>
  /// <param name="output">Receives the text in UTF-8.</param>
  /// <exception cref="ObjectDisposedException">The server closed.</exception>
  public void WriteMetrics(IBufferWriter<byte> output) => metrics.Write(output);
}
