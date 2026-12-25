using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// Gates by key, each made as a holder first asks for it and dropped once no holder holds or waits for it, so the keys
/// that take turns cost nothing while no one uses them, and keys that come and go leave nothing behind.
/// </summary>
/// <param name="comparer">Compares the keys; null for the default comparer of the key's type.</param>
internal sealed class KeyedGates<TKey>(IEqualityComparer<TKey> comparer = null) where TKey : notnull
{
  readonly Dictionary<TKey, Entry> Entries = new(comparer);

  sealed class Entry
  {
    internal readonly AsyncGate Gate = new();
    internal int Users;
  }

  /// <summary>The number of keys whose gates someone holds or waits for now.</summary>
  internal int Count
  {
    get
    {
      lock (Entries)
        return Entries.Count;
    }
  }

  /// <summary>Takes the gate of a key, and returns what lets it go.</summary>
  internal async ValueTask<IDisposable> EnterAsync(TKey key, CancellationToken cancellationToken = default)
  {
    var entry = Join(key);
    try
    {
      return new Turn(this, key, entry, await entry.Gate.EnterAsync(cancellationToken).ConfigureAwait(false));
    }
    catch
    {
      Leave(key, entry);
      throw;
    }
  }

  /// <summary>
  /// Takes the gate of a key if no one holds it, without waiting, for a caller that would rather come back later than
  /// wait, and returns what lets it go; null if someone holds the gate.
  /// </summary>
  internal IDisposable TryEnter(TKey key)
  {
    var entry = Join(key);
    if (entry.Gate.TryEnter(out var held))
      return new Turn(this, key, entry, held);
    Leave(key, entry);
    return null;
  }

  Entry Join(TKey key)
  {
    lock (Entries)
    {
      if (!Entries.TryGetValue(key, out var entry))
        Entries[key] = entry = new Entry();
      ++entry.Users;
      return entry;
    }
  }

  void Leave(TKey key, Entry entry)
  {
    lock (Entries)
    {
      if (--entry.Users == 0)
        Entries.Remove(key);
    }
  }

  sealed class Turn(KeyedGates<TKey> gates, TKey key, Entry entry, AsyncGate.Held held) : IDisposable
  {
    int disposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref disposed, 1) != 0)
        return;
      held.Dispose();
      gates.Leave(key, entry);
    }
  }
}
