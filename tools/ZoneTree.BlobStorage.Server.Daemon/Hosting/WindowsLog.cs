using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>Writes each line as an entry of the Windows Application log. The line is the event's insertion string, independent of OS language.</summary>
[SupportedOSPlatform("windows")]
sealed class WindowsLog(ServiceInstance instance) : TextWriter
{
  readonly EventLog events = new("Application", ".", instance.Id);
  public override Encoding Encoding => Encoding.UTF8;

  /// <summary>The level of a line, which follows its time. The storage writes "ZoneTree" before it.</summary>
  internal static EventLogEntryType Level(string line)
  {
    var level = line.AsSpan(line.IndexOf(' ') + 1);
    if (level.StartsWith("ZoneTree ", StringComparison.Ordinal))
      level = level["ZoneTree ".Length..];
    // Without a time, it is what a command writes when it fails.
    return level.StartsWith("error", StringComparison.Ordinal) || line.StartsWith("ztblobd run:", StringComparison.Ordinal) ? EventLogEntryType.Error
        : level.StartsWith("warn", StringComparison.Ordinal) ? EventLogEntryType.Warning : EventLogEntryType.Information;
  }

  public override void WriteLine(string line)
  {
    if (string.IsNullOrWhiteSpace(line))
      return;
    try
    {
      events.WriteEntry(line.Length > 30000 ? line[..30000] : line, Level(line), 1);
    }
    catch (Exception e) when (e is Win32Exception or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      // An unavailable or full event log must not fail what the line tells of.
    }
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      events.Dispose();
    base.Dispose(disposing);
  }

  public static void Read(ServiceInstance instance, bool follow)
  {
    long last = 0;
    var initial = true;
    do
    {
      var filter = $"*[System[Provider[@Name='{instance.Id}'] and EventRecordID > {last}]]";
      var query = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = initial };
      using (var reader = new EventLogReader(query))
      {
        var recent = new Stack<string>();
        while (reader.ReadEvent() is { } entry)
        {
          using (entry)
          {
            last = Math.Max(last, entry.RecordId ?? 0);
            var message = entry.Properties.FirstOrDefault()?.Value?.ToString();
            if (!initial)
              Console.WriteLine(message);
            else
            {
              recent.Push(message);
              if (recent.Count == 50)
                break;
            }
          }
        }
        foreach (var line in recent)
          Console.WriteLine(line);
      }
      initial = false;
      if (follow)
        Thread.Sleep(1000);
    } while (follow);
  }
}
