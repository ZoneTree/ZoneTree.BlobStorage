using System.Collections.Concurrent;
using ZoneTree.Logging;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The records of a container that cannot be read. Each is logged once, and its container goes on without it. A record
/// that a count of the records met may own bytes no count holds, so the container reclaims nothing such a record may
/// own until a write replaces or deletes it. The saved totals keep the keys of those.
/// </summary>
internal sealed class BlobDamage(string container, IZoneTreeLogger logger)
{
  readonly ConcurrentDictionary<string, byte> Reported = new();
  readonly ConcurrentDictionary<string, byte[]> NotCounted = new();

  /// <summary>The damaged records met that no write replaced or deleted.</summary>
  internal int Count => Reported.Count;

  /// <summary>The keys of the damaged records whose bytes no count holds.</summary>
  internal byte[][] Uncounted => [.. NotCounted.Values];

  /// <summary>Whether a damaged record may own bytes of any volume.</summary>
  internal bool HoldsVolumes => !NotCounted.IsEmpty;

  /// <summary>Whether a damaged record may own parts that look like no record's. A part's own record owns none.</summary>
  internal bool HoldsParts => NotCounted.Values.Any(key => BlobKeys.KindOf(key) != BlobKeys.Part);

  /// <summary>Logs a record that cannot be read, the first time it is met.</summary>
  internal void Report(ReadOnlySpan<byte> key)
  {
    if (Reported.TryAdd(Convert.ToHexString(key), 0))
      logger.LogError($"The record of {BlobKeys.Describe(key)} in container '{container}' is damaged and cannot be read.");
  }

  /// <summary>Takes the damaged records a count of the records left out, as the store opens.</summary>
  internal void Load(byte[][] keys)
  {
    foreach (var key in keys)
    {
      Report(key);
      NotCounted[Convert.ToHexString(key)] = key;
    }
    if (keys.Length != 0)
      logger.LogWarning($"Container '{container}' has {keys.Length} damaged records. It frees no disk space until they are deleted or overwritten.");
  }

  /// <summary>Forgets a damaged record that a write replaced or deleted.</summary>
  internal void Clear(ReadOnlySpan<byte> key)
  {
    var name = Convert.ToHexString(key);
    NotCounted.TryRemove(name, out _);
    Reported.TryRemove(name, out _);
  }
}
