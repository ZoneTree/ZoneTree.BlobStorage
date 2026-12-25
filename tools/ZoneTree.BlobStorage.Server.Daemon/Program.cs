using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using ZoneTree.BlobStorage.Server.Daemon;

[assembly: SupportedOSPlatform("linux")]

if (Cli.CommandOf(args) != "run")
  return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, default);

using var stop = new CancellationTokenSource();
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, stop.Token);

void Stop(PosixSignalContext context)
{
  context.Cancel = true;
  stop.Cancel();
}
