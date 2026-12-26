using System.Diagnostics;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;

namespace ZoneTree.BlobStorage.Server;

public sealed partial class ZoneTreeBlobServer
{
  readonly TimeSpan drainTimeout;
  readonly Lock drainGate = new();
  readonly TaskCompletionSource listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
  readonly TaskCompletionSource<int> drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  Task<int> drain;

  /// <summary>Completes when an administrative drain has closed the connections. The host still owns disposal.</summary>
  public Task<int> Drained => drained.Task;

  /// <summary>Stop accepting connections and let active transfers finish. Returns the number of busy connections at timeout.</summary>
  /// <remarks>The first drain sets the deadline. Zero interrupts immediately. Dispose the host after draining.</remarks>
  public Task<int> DrainAsync(TimeSpan? timeout = null)
  {
    BeginDrain(timeout ?? drainTimeout, null, null);
    return Drained;
  }

  // The initiating RPC cannot wait for its own reply to be written. Publish
  // Drained only after PureGate returns the reply buffer or the peer leaves.
  async Task<SocketResponse> RequestDrainAsync(BlobSession caller, SocketRequest request)
  {
    if (!caller.Admin)
      throw new UnauthorizedAccessException("Draining requires administrator access.");
    var reader = new FormatReader(request.Payload);
    var ticks = reader.ReadLong();
    reader.EnsureEnd();
    var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var result = BeginDrain(ticks == -1 ? drainTimeout : TimeSpan.FromTicks(ticks), caller.Peer, answered.Task);
    try
    {
      var count = await result.ConfigureAwait(false);
      return WireOutput.Reply(request, WireBlobCalls.Drain.Reply, count, () => answered.TrySetResult());
    }
    catch
    {
      answered.TrySetResult();
      throw;
    }
  }

  Task<int> BeginDrain(TimeSpan timeout, SocketPeer caller, Task answered)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
    lock (drainGate)
    {
      ObjectDisposedException.ThrowIf(disposed != 0, this);
      if (drain != null)
      {
        if (caller != null)
          throw new InvalidOperationException("The server is already draining.");
        return drain;
      }
      drain = StopRequestsAsync(timeout, caller);
      _ = FinishDrainAsync(drain, caller, answered);
      return drain;
    }
  }

  async Task<int> StopRequestsAsync(TimeSpan timeout, SocketPeer caller)
  {
    await listening.Task.ConfigureAwait(false);
    var start = Stopwatch.GetTimestamp();
    users.Seal();
    foreach (var listener in listeners)
      await listener.StopAcceptingAsync().ConfigureAwait(false);

    var pending = handler.Connections.Values.ToList();
    do
    {
      pending.RemoveAll(session => session.IsRevoked || session.EndIfIdle());
      var remaining = timeout - Stopwatch.GetElapsedTime(start);
      if (pending.Count == 0 || remaining <= TimeSpan.Zero || stopping.IsCancellationRequested)
        break;
      await Task.Delay(remaining < TimeSpan.FromMilliseconds(20) ? remaining : TimeSpan.FromMilliseconds(20))
          .ConfigureAwait(false);
    } while (true);

    await Task.WhenAll(handler.Connections.Keys.Where(peer => peer != caller)
        .Select(peer => peer.CloseGracefullyAsync().AsTask())).ConfigureAwait(false);
    return pending.Count;
  }

  async Task FinishDrainAsync(Task<int> result, SocketPeer caller, Task answered)
  {
    try
    {
      var count = await result.ConfigureAwait(false);
      if (caller != null)
      {
        await Task.WhenAny(answered, caller.Completion).ConfigureAwait(false);
        await caller.CloseGracefullyAsync().ConfigureAwait(false);
      }
      drained.TrySetResult(count);
    }
    catch (Exception error)
    {
      drained.TrySetException(error);
    }
  }
}
