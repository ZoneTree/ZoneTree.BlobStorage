using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Prepares a Windows console for the symbols and colors of the output, and leaves it as it was.</summary>
[SupportedOSPlatform("windows")]
sealed partial class WindowsConsole : IDisposable
{
  const int StandardOutput = -11;
  const uint VirtualTerminal = 4;
  readonly Encoding encoding;
  readonly uint? mode;

  WindowsConsole()
  {
    encoding = Console.OutputEncoding;
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    if (GetMode(Handle(StandardOutput), out var current) && SetMode(Handle(StandardOutput), current | VirtualTerminal))
      mode = current;
  }

  /// <summary>Prepares the console, or returns null if the output does not go to one.</summary>
  internal static WindowsConsole Open()
  {
    if (Console.IsOutputRedirected)
      return null;
    try { return new(); }
    catch (IOException) { return null; }
  }

  public void Dispose()
  {
    if (mode is { } before)
      SetMode(Handle(StandardOutput), before);
    try { Console.OutputEncoding = encoding; }
    catch (IOException) { }
  }

  /// <summary>The handle of standard output, which is no console in a pipe.</summary>
  internal static nint Output => Handle(StandardOutput);

  [LibraryImport("kernel32.dll", EntryPoint = "GetStdHandle")]
  private static partial nint Handle(int which);

  [LibraryImport("kernel32.dll", EntryPoint = "GetConsoleMode")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool GetMode(nint console, out uint mode);

  [LibraryImport("kernel32.dll", EntryPoint = "SetConsoleMode")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool SetMode(nint console, uint mode);
}
