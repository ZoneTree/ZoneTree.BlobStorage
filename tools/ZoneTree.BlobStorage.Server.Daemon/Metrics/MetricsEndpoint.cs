using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>
/// Answers <c>GET /metrics</c> over HTTP/1.1, one request per connection. Connections, the size of a request and the
/// time of an exchange are bounded, so a client cannot hold more than its share of the server.
/// </summary>
sealed class MetricsEndpoint : IAsyncDisposable
{
  internal const string Path = "/metrics";
  const int MaxConnections = 16;
  const int MaxHeadBytes = 8 * 1024;

  /// <summary>The time a client has for a whole exchange.</summary>
  internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

  readonly Socket listener;
  readonly X509Certificate2 certificate;
  readonly byte[] token;
  readonly CancellationTokenSource stopping = new();
  readonly SemaphoreSlim slots = new(MaxConnections, MaxConnections);
  Action<IBufferWriter<byte>> write;
  Task accepting = Task.CompletedTask;

  /// <summary>Takes the address, so that a busy one fails before the storage opens. Requests wait until <see cref="Serve"/>.</summary>
  /// <param name="endpoint">The address to listen on.</param>
  /// <param name="certificate">Serves HTTPS with it; null for HTTP.</param>
  /// <param name="token">The bearer token requests need; null for none.</param>
  internal MetricsEndpoint(EndPoint endpoint, X509Certificate2 certificate, string token)
  {
    this.certificate = certificate;
    this.token = token == null ? null : Hash(token);
    listener = new Socket(endpoint.AddressFamily, SocketType.Stream, endpoint is IPEndPoint ? ProtocolType.Tcp : ProtocolType.Unspecified);
    try
    {
      listener.Bind(endpoint);
      listener.Listen();
    }
    catch (SocketException error)
    {
      listener.Dispose();
      throw new IOException($"Cannot serve metrics on {DaemonConfig.Describe(endpoint)}: {error.Message}", error);
    }
  }

  internal string Address => listener.LocalEndPoint is IPEndPoint ip
      ? $"{(certificate == null ? "http" : "https")}://{ip}{Path}" : $"{DaemonConfig.Describe(listener.LocalEndPoint)} {Path}";

  /// <summary>Starts to answer with what a writer writes.</summary>
  internal void Serve(Action<IBufferWriter<byte>> writer)
  {
    write = writer;
    accepting = AcceptAsync();
  }

  async Task AcceptAsync()
  {
    while (!stopping.IsCancellationRequested)
    {
      await slots.WaitAsync().ConfigureAwait(false);
      Socket client = null;
      try
      {
        client = await listener.AcceptAsync(stopping.Token).ConfigureAwait(false);
        _ = AnswerAsync(client);
      }
      catch (OperationCanceledException) { }
      catch (SocketException error)
      {
        // As when the process has no file descriptor left. The storage goes on, and so do later scrapes.
        Log.Warn($"cannot accept a metrics connection: {error.Message}");
        await Task.Delay(TimeSpan.FromSeconds(1), stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      }
      finally
      {
        if (client == null)
          slots.Release();
      }
    }
  }

  async Task AnswerAsync(Socket client)
  {
    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    try
    {
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
      timeout.CancelAfter(Timeout);
      await using Stream network = new NetworkStream(client, ownsSocket: true);
      await using var tls = certificate == null ? null : new SslStream(network, leaveInnerStreamOpen: true);
      if (tls != null)
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token).ConfigureAwait(false);
      var stream = tls ?? network;
      if (await ReadHeadAsync(stream, timeout.Token).ConfigureAwait(false) is not { } head)
        return;
      await stream.WriteAsync(Respond(head), timeout.Token).ConfigureAwait(false);
      if (tls != null)
        await tls.ShutdownAsync().ConfigureAwait(false);
      client.Shutdown(SocketShutdown.Send);
      // A close while the client still sends would reset the connection, and could lose the reply.
      var rest = new byte[1024];
      while (await network.ReadAsync(rest, timeout.Token).ConfigureAwait(false) > 0)
      {
      }
    }
    catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
    {
      // The client left, was too slow or spoke something else.
    }
    catch (Exception error)
    {
      Log.Error($"a metrics request failed: {error}");
    }
    finally
    {
      client.Dispose();
      slots.Release();
    }
  }

  /// <summary>The request line and the headers; empty if they are too long, and null if the client left before their end.</summary>
  static async Task<string> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
  {
    var buffer = new byte[MaxHeadBytes];
    for (var length = 0; length < buffer.Length;)
    {
      var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
      if (read == 0)
        return null;
      length += read;
      if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) is var end and >= 0)
        return Encoding.Latin1.GetString(buffer, 0, end);
    }
    return string.Empty;
  }

  ReadOnlyMemory<byte> Respond(string head)
  {
    if (head.Length == 0)
      return Reply("431 Request Header Fields Too Large");
    var lines = head.Split("\r\n");
    if (lines[0].Split(' ') is not [var method, var target, var version] || !version.StartsWith("HTTP/1.", StringComparison.Ordinal))
      return Reply("400 Bad Request");
    // Without the token a client learns nothing, not even what paths there are.
    if (token != null && !IsAuthorized(lines))
      return Reply("401 Unauthorized", "WWW-Authenticate: Bearer\r\n");
    if (target.Split('?')[0] != Path)
      return Reply("404 Not Found", body: Encoding.UTF8.GetBytes($"Metrics are at {Path}.\n"));
    if (method is not ("GET" or "HEAD"))
      return Reply("405 Method Not Allowed", "Allow: GET, HEAD\r\n");
    var body = new ArrayBufferWriter<byte>(16 * 1024);
    try
    {
      write(body);
    }
    catch (ObjectDisposedException)
    {
      return Reply("503 Service Unavailable");
    }
    return Reply("200 OK", type: ZoneTreeBlobServer.MetricsContentType, body: body.WrittenMemory, withBody: method == "GET");
  }

  bool IsAuthorized(string[] lines)
  {
    const string scheme = "Bearer ";
    foreach (var line in lines.AsSpan(1))
    {
      var colon = line.IndexOf(':');
      if (colon < 0 || !line.AsSpan(0, colon).Equals("Authorization", StringComparison.OrdinalIgnoreCase))
        continue;
      var value = line[(colon + 1)..].Trim();
      return value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) &&
          CryptographicOperations.FixedTimeEquals(Hash(value[scheme.Length..].Trim()), token);
    }
    return false;
  }

  static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

  static ReadOnlyMemory<byte> Reply(string status, string headers = null, string type = "text/plain; charset=utf-8",
      ReadOnlyMemory<byte> body = default, bool withBody = true)
  {
    var reply = new ArrayBufferWriter<byte>(256 + body.Length);
    Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n{headers}Connection: close\r\n\r\n", reply);
    if (withBody)
      reply.Write(body.Span);
    return reply.WrittenMemory;
  }

  public async ValueTask DisposeAsync()
  {
    await stopping.CancelAsync().ConfigureAwait(false);
    await accepting.ConfigureAwait(false);
    listener.Dispose();
    // Every slot is free once the last exchange ended.
    for (var i = 0; i < MaxConnections; ++i)
      await slots.WaitAsync().ConfigureAwait(false);
    stopping.Dispose();
  }
}
