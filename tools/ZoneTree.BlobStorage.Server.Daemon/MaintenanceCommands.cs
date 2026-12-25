using System.Globalization;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  static async Task ManageMetadataAsync(BlobMaintenance maintenance, string command, Func<string, string> option,
      CliTerminal ui, CancellationToken token)
  {
    int Index(string flag, int fallback) => option(flag) is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;
    switch (command)
    {
      case "status":
        var status = await maintenance.GetStatusAsync(token);
        ui.Row("Merging", status.IsMerging ? "yes" : "no");
        ui.Row("Records in memory", status.InMemoryRecordCount.ToString(CultureInfo.InvariantCulture));
        ui.Row("Read-only segments", status.ReadOnlySegmentCount.ToString(CultureInfo.InvariantCulture));
        ui.Row("Disk segment records", status.DiskSegmentRecordCount.ToString(CultureInfo.InvariantCulture));
        ui.Row("Bottom segment records", status.BottomSegmentRecordCounts.Count == 0 ? "none" : string.Join(", ", status.BottomSegmentRecordCounts));
        return;
      case "checkpoint" when !bool.Parse(option("wait") ?? "false"):
        await maintenance.EvictToDiskAsync(token);
        ui.Done("Metadata checkpoint requested");
        return;
      case "checkpoint":
        await maintenance.CheckpointAsync(token);
        break;
      case "compact":
        await maintenance.CompactAsync(token);
        break;
      case "merge":
        await maintenance.StartMergeAsync(token);
        ui.Done("Metadata merge requested");
        return;
      case "merge-bottom":
        await maintenance.StartBottomSegmentsMergeAsync(Index("from", 0), Index("to", int.MaxValue), token);
        ui.Done("Bottom segment merge requested");
        return;
      case "merge-all":
        await maintenance.MergeAllBottomSegmentsAsync(token);
        break;
      case "wait":
        await maintenance.WaitForBackgroundThreadsAsync(token);
        break;
      case "cancel":
        await maintenance.TryCancelBackgroundThreadsAsync(token);
        ui.Done("Merge cancellation requested");
        return;
      default:
        throw new ArgumentException($"Unknown maintenance command '{command}'.");
    }
    ui.Done($"Metadata operation '{command}' completed");
  }
}
