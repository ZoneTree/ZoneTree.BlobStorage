using System.Globalization;

namespace ZoneTree.BlobStorage.Server;

internal static class BackupRetention
{
  /// <summary>The backups that no rule keeps. Those with a name of their own are never among them.</summary>
  internal static List<string> Expired(BlobBackupOptions options, IEnumerable<string> names)
  {
    if (!options.HasRetention)
      return [];
    var points = names.Select(static name => (Name: name, IsAutomatic: BackupNames.TryParseAutomatic(name, out var time), Time: time.UtcDateTime))
        .Where(static point => point.IsAutomatic).OrderByDescending(static point => point.Time).ToArray();
    var kept = points.Take(options.KeepLast ?? 0).Select(static point => point.Name).ToHashSet(StringComparer.Ordinal);
    kept.UnionWith(points.DistinctBy(static point => point.Time.Date).Take(options.KeepDaily ?? 0).Select(static point => point.Name));
    kept.UnionWith(points.DistinctBy(static point => (ISOWeek.GetYear(point.Time), ISOWeek.GetWeekOfYear(point.Time)))
        .Take(options.KeepWeekly ?? 0).Select(static point => point.Name));
    return [.. points.Select(static point => point.Name).Where(name => !kept.Contains(name))];
  }
}
