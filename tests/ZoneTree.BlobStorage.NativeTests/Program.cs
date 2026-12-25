using System.Runtime.CompilerServices;
using ZoneTree;
using ZoneTree.AbstractFileStream;
using ZoneTree.BlobStorage.Server;
using ZoneTree.Logging;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

if (!OperatingSystem.IsLinux() || RuntimeFeature.IsDynamicCodeSupported)
  throw new PlatformNotSupportedException("Run the published Linux Native AOT executable.");

var directory = Directory.CreateTempSubdirectory("blob-volume-");
try
{
  await CheckVolumeAsync(directory.FullName);
  await CheckRecordsAsync(Path.Combine(directory.FullName, "records"));
  await EndToEnd.RunAsync(Path.Combine(directory.FullName, "server"));
  if (args is [var daemon])
    await new DaemonCheck(Path.GetFullPath(daemon)).RunAsync(directory.FullName);
  Console.WriteLine("Native volume, extent checksum, lease and ZoneTree recovery checks passed.");
}
finally
{
  directory.Delete(recursive: true);
}

static async Task CheckRecordsAsync(string directory)
{
  ZoneTreeFactory<byte[], byte[]> Factory() => new ZoneTreeFactory<byte[], byte[]>().SetDataDirectory(directory);

  var key = BlobKeys.OfBlob("photos/東京.png");
  var value = new byte[8192];
  value[0] = 42;
  using (var records = Factory().Create())
  {
    records.Upsert(key, value);
    await records.SyncWalAsync();
  }

  using var reopened = Factory().Open();
  if (!reopened.TryGet(key, out var stored) || !value.AsSpan().SequenceEqual(stored))
    throw new InvalidDataException("A ZoneTree record changed after reopening.");
}

static async Task CheckVolumeAsync(string directory)
{
  const int block = BlobExtentFormat.BlockSize;
  var files = new LocalFileStreamProvider();
  var key = BlobKeys.OfBlob("photos/東京.png");
  var write = Guid.NewGuid();
  var index = BlobExtentFormat.PartIndex(2, 1);
  var payload = new byte[block + 17];
  new Random(42).NextBytes(payload);
  var header = BlobExtentFormat.CreateHeader(key, write, index, payload);
  var volume = BlobVolume.Create(files, directory, 1, 1, 1024 * 1024, Delete);
  try
  {
    await volume.WriteAsync(BlobVolume.HeaderSize, header, payload, default);
    await volume.FlushAsync();
    volume.Seal(-1);
  }
  finally
  {
    volume.Close();
  }

  var reopened = BlobVolume.Open(files, volume.Path, 1, 1, new ConsoleLogger(), Delete);
  try
  {
    var bytes = new byte[header.Length + payload.Length];
    if (reopened.Length != BlobVolume.HeaderSize + bytes.Length ||
        await reopened.ReadAsync(BlobVolume.HeaderSize, bytes, default) != bytes.Length ||
        !BlobExtentFormat.TryRead(bytes, out var extent) ||
        extent.WriteId != write || BlobExtentFormat.SplitPartIndex(extent.Index) != (2, 1) ||
        !BlobExtentFormat.Holds(bytes, extent, key) ||
        !bytes.AsSpan(extent.Length).SequenceEqual(payload))
      throw new InvalidDataException("Reopening the volume changed the extent.");

    if (!BlobExtentFormat.BlockMatches(bytes, extent, 0, bytes.AsSpan(extent.Length, block)) ||
        !BlobExtentFormat.BlockMatches(bytes, extent, 1, bytes.AsSpan(extent.Length + block)))
      throw new InvalidDataException("Valid payload failed verification.");

    bytes[^1] ^= 1;
    if (BlobExtentFormat.BlockMatches(bytes, extent, 1, bytes.AsSpan(extent.Length + block)))
      throw new InvalidDataException("Corrupted payload passed verification.");

    bytes[extent.Length - 1] ^= 1;
    if (BlobExtentFormat.TryRead(bytes, out _))
      throw new InvalidDataException("Corrupted header passed verification.");

    if (!reopened.TryAcquire())
      throw new InvalidOperationException("Failed to lease the volume.");
    reopened.DeleteWhenReleased();
    if (!File.Exists(reopened.Path) || reopened.TryAcquire())
      throw new InvalidOperationException("A retiring volume must only serve existing leases.");
    reopened.Release();
    if (File.Exists(reopened.Path))
      throw new InvalidOperationException("The released volume was not deleted.");
  }
  finally
  {
    reopened.Close();
  }

  static void Delete(BlobVolume volume) => File.Delete(volume.Path);
}
