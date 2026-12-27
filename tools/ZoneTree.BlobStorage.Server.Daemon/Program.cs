using System.Runtime.InteropServices;
using ZoneTree.BlobStorage.Server.Daemon;

if (OperatingSystem.IsWindows() && args is ["--windows-service", "--name", var name, "--data", var data] && ServiceInstance.Valid(name))
  return WindowsService.Dispatch(new ServiceInstance(name), data);

using var console = OperatingSystem.IsWindows() ? WindowsConsole.Open() : null;
// Only run intercepts interrupts. Ctrl+C at a password prompt still ends the command.
if (Cli.CommandOf(args) != "run")
  return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, default);

// On Windows, these are Ctrl+C and the shutdown of the system.
using var stop = new CancellationTokenSource();
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, stop.Token);

void Stop(PosixSignalContext context)
{
  context.Cancel = true;
  stop.Cancel();
}
