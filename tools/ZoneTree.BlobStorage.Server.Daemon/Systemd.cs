using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

static class Systemd
{
  /// <summary>Tells the service manager a state, such as <c>READY=1</c>, when <c>NOTIFY_SOCKET</c> names one.</summary>
  public static bool Notify(string state) => OperatingSystem.IsLinux() && Notify(Environment.GetEnvironmentVariable("NOTIFY_SOCKET"), state);

  /// <summary>
  /// Sends a state as one datagram on the Unix socket at <paramref name="socket"/>: a path, or an abstract name
  /// written with a leading '@'.
  /// </summary>
  public static bool Notify(string socket, string state)
  {
    if (string.IsNullOrEmpty(socket) || socket[0] is not ('/' or '@'))
      return false;
    // An abstract name starts with a NUL byte; '@' stands for it in the variable.
    var path = socket[0] == '@' ? "\0" + socket[1..] : socket;
    try
    {
      using var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
      notify.SendTo(Encoding.UTF8.GetBytes(state), new UnixDomainSocketEndPoint(path));
      return true;
    }
    catch (SocketException e)
    {
      Console.Error.WriteLine($"cannot notify the service manager socket={socket}: {e.Message}");
      return false;
    }
  }
}
