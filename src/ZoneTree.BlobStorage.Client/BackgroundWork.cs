using System.Collections.Concurrent;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Client;

internal sealed class BackgroundWork
{
  // The work the current thread of execution runs, so a stop it makes does not wait for it.
  static readonly AsyncLocal<Work> Current = new();

  readonly string owner;
  readonly string trail;
  readonly IZoneTreeLogger logger;
  readonly TimeSpan stopTimeout;
  readonly BackgroundWork parent;
  // Cancelled as the owner stops, and disposed once its work ended; the work that stopped it still reads its token.
  readonly CancellationTokenSource stopping;
  readonly CancellationToken token;
  // Completes once the stop's cancellation of the token ended, so the token source is disposed only after it.
  readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
  readonly ConcurrentDictionary<long, Work> running = new();
  readonly ConcurrentDictionary<BackgroundWork, byte> children = new();
  long lastId;
  int stopped;

  internal BackgroundWork(string owner, IZoneTreeLogger logger, TimeSpan stopTimeout)
      : this(owner, logger, stopTimeout, null)
  {
  }

  BackgroundWork(string owner, IZoneTreeLogger logger, TimeSpan stopTimeout, BackgroundWork parent)
  {
    ArgumentNullException.ThrowIfNull(owner);
    ArgumentNullException.ThrowIfNull(logger);
    this.owner = owner;
    this.logger = logger;
    this.stopTimeout = stopTimeout;
    this.parent = parent;
    trail = parent == null ? Capitalized(owner) : $"{parent.trail}, {owner}";
    stopping = parent == null ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(parent.token);
    token = stopping.Token;
  }

  /// <summary>One piece of work that runs: its name, and when it ends.</summary>
  sealed class Work(string name, BackgroundWork owner, bool mustFinish = false)
  {
    internal string Name { get; } = name;

    /// <summary>Whether the work runs even as its owner stops, so its failures count then too.</summary>
    internal bool MustFinish { get; } = mustFinish;

    internal BackgroundWork Owner { get; } = owner;

    internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  /// <summary>Cancelled once the owner, or an owner above it, stops.</summary>
  internal CancellationToken Stopping => token;

  /// <summary>Whether the owner stops, or an owner above it does: it starts no more work.</summary>
  internal bool IsStopping => Volatile.Read(ref stopped) != 0 || token.IsCancellationRequested;


  /// <summary>Starts a piece of work that runs once, off the caller's thread.</summary>
  /// <returns>Whether it started: work started once the owner stops does not run.</returns>
  internal bool Start(string name, Func<CancellationToken, Task> work)
  {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(work);
    var entry = new Work(name, this);
    var id = Interlocked.Increment(ref lastId);
    // The work is known before the stop is read, so a stop that begins meanwhile either finds it or refuses it.
    running[id] = entry;
    if (IsStopping)
    {
      running.TryRemove(id, out _);
      entry.Ended.TrySetResult();
      return false;
    }
    _ = Task.Run(() => RunAsync(id, entry, work));
    return true;
  }

  /// <summary>
  /// Starts work that must run even once the owner stops, as the end of what a closed connection held, which would
  /// otherwise hold gates or files open: it runs off the caller's thread without the owner's token, its failure is
  /// logged as any other's, and a stop that has not begun waiting waits for it.
  /// </summary>
  internal void Finish(string name, Func<Task> work)
  {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(work);
    var entry = new Work(name, this, mustFinish: true);
    var id = Interlocked.Increment(ref lastId);
    running[id] = entry;
    _ = Task.Run(() => RunAsync(id, entry, _ => work()));
  }

  async Task RunAsync(long id, Work entry, Func<CancellationToken, Task> work)
  {
    Current.Value = entry;
    var traces = logger.IsEnabled(ZoneTreeLogLevel.Trace);
    if (traces)
      logger.LogTrace($"{trail}: starts '{entry.Name}'.");
    try
    {
      await work(token).ConfigureAwait(false);
      if (traces)
        logger.LogTrace($"{trail}: '{entry.Name}' ended.");
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested && !entry.MustFinish)
    {
      // The owner stops, which ends its work; work that must finish takes no token, so its cancellation is its own.
      if (traces)
        logger.LogTrace($"{trail}: '{entry.Name}' ended as its owner stops.");
    }
    catch (Exception error)
    {
      Report(entry.Name, error, entry.MustFinish);
    }
    finally
    {
      running.TryRemove(id, out _);
      entry.Ended.TrySetResult();
    }
  }

  /// <summary>Logs a failure of a piece of work; once the owner stops, only one of work that must finish.</summary>
  void Report(string name, Exception error, bool mustFinish = false)
  {
    if (IsStopping && !mustFinish)
      return;
    try
    {
      logger.LogError($"The background work '{name}' of {owner} failed.", error);
    }
    catch (Exception)
    {
      // A logger that fails loses the report; the work ended either way.
    }
  }

  /// <summary>A child owner, such as one object's work within a role's, which stops with this owner or on its own.</summary>
  internal BackgroundWork Child(string childOwner)
  {
    var child = new BackgroundWork(childOwner, logger, stopTimeout, this);
    children[child] = 0;
    // A child made as this owner stops starts no work.
    if (IsStopping)
      child.Cancel();
    return child;
  }

  /// <summary>
  /// Begins the owner's stop without waiting, for a caller that may not wait, as one that holds a lock its work takes:
  /// it starts no more work and its token is cancelled; <see cref="StopAsync"/>, its own or a parent's, waits for it.
  /// </summary>
  internal void Cancel() => _ = BeginStop();

  /// <summary>
  /// Begins the stop once, whoever calls first: the owner starts no more work, and its token is cancelled. The work the
  /// cancellation resumes runs off the caller's thread, which may hold a lock or be closing what it belongs to.
  /// </summary>
  /// <returns>A task that completes once the token's cancellation ended.</returns>
  Task BeginStop()
  {
    if (Interlocked.Exchange(ref stopped, 1) == 0)
      _ = CancelAsync();
    return cancelled.Task;
  }

  async Task CancelAsync()
  {
    try
    {
      await stopping.CancelAsync().ConfigureAwait(false);
    }
    catch (Exception error)
    {
      // A callback that work registered on the token failed; the stop runs because of it, so it is logged.
      Report("cancels its work", error, mustFinish: true);
    }
    finally
    {
      cancelled.TrySetResult();
    }
  }

  /// <summary>
  /// Stops the owner: it starts no more work, its token is cancelled, and the stop waits for its children and its work
  /// to end, logging the names of what still runs once its timeout passed; then its token source goes. A stop that is
  /// already in progress is waited for too.
  /// </summary>
  internal async Task StopAsync()
  {
    await BeginStop().ConfigureAwait(false);
    var self = Current.Value;
    var stops = children.Keys.Select(child => child.StopAsync()).ToList();
    var ending = Task.WhenAll(running.Values.Where(work => !ReferenceEquals(self, work)).Select(work => work.Ended.Task)
        .Concat(stops));
    try
    {
      await ending.WaitAsync(stopTimeout).ConfigureAwait(false);
    }
    catch (TimeoutException)
    {
      // A child names its own work as its stop waits for it.
      var still = running.Values.Where(work => !ReferenceEquals(self, work)).Select(work => work.Name).ToArray();
      if (still.Length != 0)
        logger.LogWarning($"{Capitalized(owner)} waits for its background work {string.Join(", ", still.Select(name => $"'{name}'"))}, which did not end within {stopTimeout}.");
      await ending.ConfigureAwait(false);
    }
    parent?.children.TryRemove(this, out _);
    // Its work ended, so nothing waits on its token source any more; the work that stopped it reads only its token.
    stopping.Dispose();
  }

  static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
