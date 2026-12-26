using System.Buffers;
using System.Text;
using ZoneTree.BlobStorage.Server.Daemon;

namespace ZoneTree.BlobStorage.Server.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BackupPartsTests
{
  const long MiB = 1024 * 1024;

  [Test]
  public void ABackupWaitsForTheWritesFromBeforeItAndForNoLaterOnes()
  {
    var volume = new BlobWriterVolume(null, 1, 1, 100 * MiB, null, null);
    Assert.That(volume.SettleAsync().IsCompleted, Is.True);
    Assert.That(volume.TryReserve(1000, out var first), Is.True);
    Assert.That(volume.TryReserve(1000, out var second), Is.True);
    var settled = volume.SettleAsync();
    Assert.That(volume.TryReserve(1000, out var later), Is.True);
    volume.EndWrite(second);
    volume.EndWrite(later);
    Assert.That(settled.IsCompleted, Is.False, "The first write can still fill its bytes.");
    // Another backup has a write more to wait for.
    Assert.That(volume.TryReserve(1000, out var last), Is.True);
    var again = volume.SettleAsync();
    volume.EndWrite(first);
    Assert.That(settled.Wait(TimeSpan.FromSeconds(10)), Is.True);
    Assert.That(again.IsCompleted, Is.False);
    volume.EndWrite(last);
    Assert.That(again.Wait(TimeSpan.FromSeconds(10)), Is.True);
    Assert.That(volume.SettleAsync().IsCompleted, Is.True);
  }

  static HashSet<string> Chunks(IEnumerable<(string Key, int Length)> records)
  {
    HashSet<string> chunks = [];
    var rows = new ArrayBufferWriter<byte>();
    void Cut()
    {
      var content = RecordChunks.Encode(rows.WrittenSpan);
      var hash = System.Security.Cryptography.SHA256.HashData(rows.WrittenSpan);
      Assert.That(RecordChunks.TryDecode(content, hash, out var decoded), Is.True);
      Assert.That(decoded.AsSpan().SequenceEqual(rows.WrittenSpan), Is.True);
      chunks.Add(BackupNames.Chunk(hash));
      rows.ResetWrittenCount();
    }

    foreach (var (key, length) in records)
    {
      var before = rows.WrittenCount;
      var bytes = Encoding.UTF8.GetBytes(key);
      RecordChunks.AppendRow(rows, bytes, new byte[length]);
      if (RecordChunks.EndsAfter(bytes, rows.WrittenCount - before, rows.WrittenCount))
        Cut();
    }
    if (rows.WrittenCount != 0)
      Cut();
    return chunks;
  }

  [TestCase(100, 200_000)]
  [TestCase(4000, 10_000)]
  public void AChangedRecordChangesOnlyTheChunksAroundIt(int length, int count)
  {
    var records = Enumerable.Range(0, count).Select(i => (Key: $"blob/{i:D7}", Length: length)).ToList();
    var before = Chunks(records);
    Assert.That((long)count * (length + 20) / before.Count, Is.InRange(80 * 1024, 300 * 1024), "The size of a typical chunk");
    records.Insert(count / 2, ($"blob/{count / 2 - 1:D7}+", length));
    Assert.That(Chunks(records).Except(before).Count(), Is.LessThanOrEqualTo(4));
    records.RemoveAt(count / 3);
    records[count / 4] = (records[count / 4].Key, length + 1);
    Assert.That(Chunks(records).Except(before).Count(), Is.LessThanOrEqualTo(12));
  }

  [Test]
  public void DamagedChunksAreRefused()
  {
    var rows = new ArrayBufferWriter<byte>();
    RecordChunks.AppendRow(rows, "key"u8, new byte[500]);
    var hash = System.Security.Cryptography.SHA256.HashData(rows.WrittenSpan);
    var content = RecordChunks.Encode(rows.WrittenSpan);
    Assert.That(content, Has.Length.LessThan(100));
    for (var i = 0; i < content.Length; ++i)
    {
      var damaged = content.ToArray();
      damaged[i] ^= 0x41;
      Assert.That(RecordChunks.TryDecode(damaged, hash, out _), Is.False, $"{i}");
      Assert.That(RecordChunks.TryDecode(content.AsSpan(0, i), hash, out _), Is.False, $"{i}");
    }
  }

  [Test]
  public void PiecesCoverAGrowingVolumeWithoutChanging()
  {
    // Every backup stores what its plan lacks. None sends much again, and a slow volume leaves few pieces.
    foreach (var step in new[] { 4096L, 300 * 1024, 5 * MiB, 200 * MiB })
    {
      Dictionary<long, long> stored = [];
      var sent = 0L;
      var length = 4096L;
      for (var i = 0; i < 500 && length < 1024 * MiB; ++i, length += step)
      {
        var plan = VolumePieces.Plan(length, stored);
        Assert.That(plan[0].Piece.Start, Is.Zero);
        Assert.That(plan[^1].Piece.End, Is.EqualTo(length));
        foreach (var (before, after) in plan.Zip(plan.Skip(1)))
          Assert.That(after.Piece.Start, Is.EqualTo(before.Piece.End));
        foreach (var (piece, isStored) in plan.Where(item => !item.IsStored))
        {
          Assert.That(piece.Length, Is.LessThanOrEqualTo(VolumePieces.PieceSize));
          stored[piece.Start] = Math.Max(piece.End, stored.GetValueOrDefault(piece.Start));
          sent += piece.Length;
        }
        Assert.That(plan, Has.Count.LessThanOrEqualTo(20 + length / MiB), $"{step}");
        Assert.That(VolumePieces.Plan(length, stored).All(item => item.IsStored), Is.True);
      }
      Assert.That(sent, Is.LessThan(length * (step < MiB ? 10 : 1.01)), $"{step}");
    }
    // A cut-off backup leaves gaps, and only those are sent.
    var gaps = VolumePieces.Plan(200 * MiB, new Dictionary<long, long> { [0] = 64 * MiB, [128 * MiB] = 192 * MiB });
    Assert.That(gaps.Where(item => !item.IsStored).Select(item => item.Piece),
        Is.EqualTo(new[] { new VolumePiece(64 * MiB, 128 * MiB), new VolumePiece(192 * MiB, 200 * MiB) }));
    // After a crash a volume can end before a piece does.
    Assert.That(VolumePieces.Plan(10 * MiB, new Dictionary<long, long> { [0] = 12 * MiB }).Single(), Is.EqualTo((new VolumePiece(0, 12 * MiB), true)));
  }

  [Test]
  public void RetentionKeepsWhatAnyRuleWants()
  {
    var start = new DateTimeOffset(2026, 3, 2, 0, 30, 0, TimeSpan.Zero);
    var names = Enumerable.Range(0, 24 * 60).Select(hour => BackupNames.Automatic(start.AddHours(hour))).Append("before-upgrade").ToArray();
    string[] Kept(BlobBackupOptions options) => [.. names.Except(BackupRetention.Expired(options, names)).Where(name => name != "before-upgrade")];
    Assert.That(Kept(new()), Has.Length.EqualTo(names.Length - 1));
    Assert.That(Kept(new() { KeepLast = 24 }), Is.EqualTo(names[^25..^1]));
    var newest = start.AddHours(24 * 60 - 1);
    Assert.That(Kept(new() { KeepDaily = 14 }), Is.EqualTo(Enumerable.Range(0, 14).Select(day => BackupNames.Automatic(newest.AddDays(-13 + day)))));
    // The last day is a Thursday, and the newest one of each week before is a Sunday.
    Assert.That(Kept(new() { KeepWeekly = 3 }), Is.EqualTo(new[] { newest.AddDays(-11), newest.AddDays(-4), newest }.Select(BackupNames.Automatic)));
    Assert.That(Kept(new() { KeepLast = 24, KeepDaily = 14, KeepWeekly = 8 }), Has.Length.EqualTo(24 + 13 + 5));
    Assert.That(BackupRetention.Expired(new() { KeepLast = 1 }, names), Has.None.EqualTo("before-upgrade"));
  }

  [Test]
  public void ABlockThatTheDiskLostIsDamage()
  {
    // Nothing is mapped at the start of a process, and its memory file fails that read as a disk does for a bad block.
    using var memory = File.OpenRead("/proc/self/mem");
    var error = Assert.Throws<IOException>(() => memory.ReadExactly(new byte[1]));
    Assert.That(new DirectoryTarget("/").IsDamage(error), Is.True, error.HResult.ToString(System.Globalization.CultureInfo.InvariantCulture));
  }

  [Test]
  public void OnlyNamesOfBackupsCountAsTheirContents()
  {
    var piece = BackupNames.Piece(BackupNames.Volume(3, 12, 0xab), new(0, 100));
    Assert.That(piece, Is.EqualTo("volumes/3/12-00000000000000ab/0-100"));
    Assert.That(BackupNames.TryParsePiece(piece, out var volume, out var range), Is.True);
    Assert.That((volume, range), Is.EqualTo((BackupNames.Volume(3, 12, 0xab), new VolumePiece(0, 100))));
    var chunk = BackupNames.Chunk(new byte[32]);
    Assert.That(BackupNames.IsContent(piece) && BackupNames.IsContent(chunk), Is.True);
    foreach (var name in new[] { "owner", "points/x", "records/notes", chunk + "0", chunk.ToUpperInvariant(), piece + "/x", "volumes/3/12/0-100",
        "volumes/03/12-00000000000000ab/0-100", "volumes/3/12-ab/0-100", "volumes/3/12-00000000000000ab/5-5" })
      Assert.That(BackupNames.IsContent(name), Is.False, name);
  }

  [TestCase("backup.example.com", "backup.example.com", 7800)]
  [TestCase("backup.example.com:9000", "backup.example.com", 9000)]
  [TestCase("10.0.0.2:7801", "10.0.0.2", 7801)]
  [TestCase("[fd00::2]:7801", "fd00::2", 7801)]
  [TestCase("[fd00::2]", "fd00::2", 7800)]
  public void BackupServersParse(string text, string host, int port)
      => Assert.That(BackupConfig.ParseServer(text), Is.EqualTo((host, port, (string)null)));

  [TestCase("")]
  [TestCase(":7800")]
  [TestCase("host:")]
  [TestCase("host:0")]
  [TestCase("host:70000")]
  [TestCase("fd00::2")]
  [TestCase("[fd00::2]7800")]
  [TestCase("[]:7800")]
  [TestCase("unix:")]
  [TestCase("https://host")]
  public void MalformedBackupServersAreRefused(string text) => Assert.Throws<ArgumentException>(() => BackupConfig.ParseServer(text));
}
