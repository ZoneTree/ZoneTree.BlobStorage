using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The host's logger, whose failures lose the entry and nothing else: the work that reports to it goes on, and keeps
/// the error it reports.
/// </summary>
internal sealed class GuardedLogger(IZoneTreeLogger logger) : IZoneTreeLogger
{
  public ZoneTreeLogLevel Level { get => logger.Level; set => logger.Level = value; }

  public bool IsEnabled(ZoneTreeLogLevel level)
  {
    try
    {
      return logger.IsEnabled(level);
    }
    catch (Exception)
    {
      return true;
    }
  }

  public void Log(ZoneTreeLogLevel level, string message, Exception exception = null)
  {
    try
    {
      logger.Log(level, message, exception);
    }
    catch (Exception)
    {
      // There is nowhere left to report it.
    }
  }
}
