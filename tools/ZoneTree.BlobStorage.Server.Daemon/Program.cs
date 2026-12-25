using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using ZoneTree.BlobStorage.Server.Daemon;

[assembly: SupportedOSPlatform("linux")]
if (args is not ["run", ..])
  return await Cli.RunAsync(args, default);

using var stop = new CancellationTokenSource();
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
return await Cli.RunAsync(args, stop.Token);

void Stop(PosixSignalContext context)
{
  context.Cancel = true;
  stop.Cancel();
}
