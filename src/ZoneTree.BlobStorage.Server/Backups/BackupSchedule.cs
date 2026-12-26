namespace ZoneTree.BlobStorage.Server;

internal static class BackupSchedule
{
  static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
  static readonly TimeSpan LastRetry = TimeSpan.FromHours(1);

  /// <summary>Runs a backup at an interval until the token ends it, and sooner after a failure.</summary>
  /// <param name="interval">The time from the start of one to the start of the next.</param>
  /// <param name="last">When the last one ran, in UTC; null to run one at once.</param>
  /// <param name="run">Runs a backup.</param>
  /// <param name="failed">Takes the error of one, and the time until it is tried again.</param>
  /// <param name="token">Ends the schedule.</param>
  internal static async Task RunAsync(TimeSpan interval, DateTime? last, Func<CancellationToken, Task> run, Action<Exception, TimeSpan> failed, CancellationToken token)
  {
    var wait = last is { } time ? time + interval - DateTime.UtcNow : TimeSpan.Zero;
    // A clock that was set back must not hold the next backup up.
    var due = Environment.TickCount64 + (long)Math.Clamp(wait.TotalMilliseconds, 0, interval.TotalMilliseconds);
    var retry = FirstRetry;
    while (true)
    {
      while (due - Environment.TickCount64 is var left and > 0)
        await Task.Delay((int)Math.Min(left, int.MaxValue), token).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      var started = Environment.TickCount64;
      try
      {
        await run(token).ConfigureAwait(false);
        due = started + (long)interval.TotalMilliseconds;
        retry = FirstRetry;
      }
      catch (Exception error) when (!token.IsCancellationRequested)
      {
        var delay = retry < interval ? retry : interval;
        failed(error, delay);
        due = Environment.TickCount64 + (long)delay.TotalMilliseconds;
        retry = retry * 2 < LastRetry ? retry * 2 : LastRetry;
      }
    }
  }
}
