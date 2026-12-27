using System.Runtime.Versioning;
using System.ServiceProcess;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>One service per process. Windows sees Running only when the daemon has opened its listeners.</summary>
[SupportedOSPlatform("windows")]
sealed class WindowsService : ServiceBase
{
  // Opening a large storage or draining can take long. Windows waits as long as it hears of progress.
  static readonly TimeSpan Beat = TimeSpan.FromSeconds(10);
  readonly string data;
  readonly CancellationTokenSource stop = new();
  Task<int> run;

  WindowsService(ServiceInstance instance, string data)
  {
    this.data = data;
    ServiceName = instance.Id;
    CanShutdown = true;
    AutoLog = false;
  }

  public static int Dispatch(ServiceInstance instance, string data)
  {
    using var service = new WindowsService(instance, data);
    using var log = new WindowsLog(instance);
    // A service has no console. What the daemon and the storage write there goes to the event log.
    Console.SetOut(log);
    Console.SetError(log);
    Log.Output = log;
    try
    {
      Run(service);
      return service.run == null ? 1 : service.ExitCode;
    }
    catch (Exception e)
    {
      Log.Error(e.Message);
      return 1;
    }
    finally
    {
      service.stop.Dispose();
    }
  }

  protected override void OnStart(string[] args)
  {
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    run = Task.Run(() => Cli.RunAsync(["run", "--data", data], Environment.GetEnvironmentVariable, stop.Token, () => ready.TrySetResult()));
    WaitFor(Task.WhenAny(run, ready.Task));
    if (run.IsCompleted)
      throw new IOException($"Server exited before reporting ready (exit {run.GetAwaiter().GetResult()}).");
    _ = StopAfterDrainAsync();
  }

  void WaitFor(Task task)
  {
    do
      RequestAdditionalTime(3 * Beat);
    while (Task.WhenAny(task, Task.Delay(Beat)).GetAwaiter().GetResult() != task);
  }

  // The drain command ends the daemon without Windows. A stop from Windows already waits in OnStop.
  async Task StopAfterDrainAsync()
  {
    try
    {
      ExitCode = await run.ConfigureAwait(false);
    }
    catch (Exception e)
    {
      Log.Error(e.Message);
      ExitCode = 1;
    }
    if (!stop.IsCancellationRequested)
      Stop();
  }

  protected override void OnShutdown() => Stop();

  protected override void OnStop()
  {
    stop.Cancel();
    WaitFor(run);
    // The completion observer logs an error. Report a failed stop to Windows.
    ExitCode = run.IsCompletedSuccessfully ? run.Result : 1;
  }
}
