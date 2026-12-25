using System.Buffers;

namespace ZoneTree.BlobStorage.Client;

/// <summary>
/// A buffer rented from the shared pool, which its owner returns by disposing it: once, whoever disposes it first, so a
/// buffer handed on to another owner is returned by the one that ends last with it.
/// </summary>
internal sealed class RentedBuffer(int length) : IDisposable
{
  byte[] array = ArrayPool<byte>.Shared.Rent(length);

  /// <summary>The rented array, which may be longer than asked for.</summary>
  internal byte[] Array => Volatile.Read(ref array) ?? throw new ObjectDisposedException(nameof(RentedBuffer));

  public void Dispose()
  {
    var rented = Interlocked.Exchange(ref array, null);
    if (rented != null)
      ArrayPool<byte>.Shared.Return(rented);
  }
}
