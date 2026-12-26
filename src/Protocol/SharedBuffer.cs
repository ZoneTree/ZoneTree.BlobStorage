using System.Buffers;

namespace ZoneTree.BlobStorage.Protocol;

/// <summary>
/// Pooled bytes with one share per reader. The last share disposed returns them to the pool.
/// Each owner disposes its share once. Bytes whose owner never does go to the garbage collector.
/// </summary>
internal sealed class SharedBuffer(int length) : IDisposable
{
  readonly byte[] array = ArrayPool<byte>.Shared.Rent(length);
  int shares = 1;

  internal Memory<byte> Memory => array.AsMemory(0, length);

  internal SharedBuffer Share()
  {
    Interlocked.Increment(ref shares);
    return this;
  }

  public void Dispose()
  {
    if (Interlocked.Decrement(ref shares) == 0)
      ArrayPool<byte>.Shared.Return(array);
  }
}
