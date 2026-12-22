using System.IO.Compression;
using Dvd360.Core;
using Dvd360.Core.Iso9660;
using Dvd360.Core.Native;
using Dvd360.Core.Video;

namespace Dvd360.Tests;

/// <summary>Bugs found and fixed in 1.3.8.</summary>
public sealed class BugFixRound3Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvd360-tests-" + Guid.NewGuid().ToString("N"));
    public BugFixRound3Tests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Theory]
    [InlineData(21, true)] [InlineData(1112, true)]                          // not ready, no media
    [InlineData(433, true)] [InlineData(1167, true)] [InlineData(1617, true)] [InlineData(55, true)] [InlineData(2, true)] // drive unplugged
    [InlineData(23, false)] [InlineData(1117, false)] [InlineData(121, false)] [InlineData(1460, false)]                   // a scratch: go on
    public void An_unplugged_drive_is_not_a_scratched_disc(int win32Error, bool gone) =>
        Assert.Equal(gone, ScsiOpticalDevice.DriveIsGone(win32Error));

    [Fact]
    public void A_cancelled_extraction_leaves_no_half_written_file()
    {
        var root = new BuildNode { Name = "", IsDirectory = true };
        root.Children.Add(new BuildNode { Name = "a.bin", Length = 100, WriteData = s => s.Write(new byte[100]) });
        root.Children.Add(new BuildNode { Name = "b.bin", Length = 4 << 20, WriteData = s => s.Write(new byte[4 << 20]) });
        string iso = Path.Combine(_dir, "x.iso"), to = Path.Combine(_dir, "out");
        IsoBuilder.Write(root, "X", iso);
        using var img = DiscImage.Open(iso);
        using var cts = new CancellationTokenSource();
        var slow = new CancelAfter(img, 200, cts);
        var fs = IsoFileSystem.TryOpen(slow, out _)!;
        slow.Armed = true;
        Assert.ThrowsAny<OperationCanceledException>(() => fs.ExtractAll(to, null, cts.Token));
        Assert.True(File.Exists(Path.Combine(to, "a.bin")));   // finished before the cancel
        Assert.False(File.Exists(Path.Combine(to, "b.bin")));  // half a file looks like a whole one
    }

    private sealed class CancelAfter(ISectorSource inner, int reads, CancellationTokenSource cts) : ISectorSource
    {
        public bool Armed;
        private int _n;
        public DiscInfo Info => inner.Info;
        public long SectorCount => inner.SectorCount;
        public bool IsRawCd => inner.IsRawCd;
        public bool KnowsDamage => inner.KnowsDamage;
        public bool IsGood(long lba) => inner.IsGood(lba);
        public ReadOnlySpan<byte> ReadRaw(long lba) => inner.ReadRaw(lba);
        public (int Length, SectorKind Kind, bool Good) ReadUserData(long lba, Span<byte> dest, SectorKind expected = SectorKind.Unknown)
        {
            if (Armed && ++_n == reads) cts.Cancel();
            return inner.ReadUserData(lba, dest, expected);
        }
    }

    [Fact]
    public void A_broken_ffmpeg_download_never_leaves_an_unusable_program()
    {
        // the second entry is damaged: unpacking stops half way
        string zip = Path.Combine(_dir, "f.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            foreach (string n in new[] { "bin/ffprobe.exe", "bin/ffmpeg.exe" })
                using (var s = z.CreateEntry(n, CompressionLevel.NoCompression).Open()) s.Write(Enumerable.Repeat((byte)(n.Length), 300_000).ToArray());
        byte[] b = File.ReadAllBytes(zip);
        b[450_000] ^= 0xFF; // inside ffmpeg.exe
        File.WriteAllBytes(zip, b);
        string tools = Path.Combine(_dir, "tools");
        Directory.CreateDirectory(tools);
        Assert.ThrowsAny<Exception>(() => VideoConverter.Unpack(zip, tools));
        Assert.False(File.Exists(Path.Combine(tools, "ffmpeg.exe")));
        Assert.Empty(Directory.GetFiles(tools, "*.part"));
    }

    [Fact]
    public void An_unlabelled_name_that_is_taken_gets_a_number()
    {
        Assert.Equal("VIDEOCD_1", RescueEngine.FreeName(_dir, "VIDEOCD_1", ".bin"));
        File.WriteAllText(Path.Combine(_dir, "VIDEOCD_1.bin"), "");
        Assert.Equal("VIDEOCD_1_2", RescueEngine.FreeName(_dir, "VIDEOCD_1", ".bin"));
        File.WriteAllText(Path.Combine(_dir, "VIDEOCD_1_2.bin.map"), "");
        Assert.Equal("VIDEOCD_1_3", RescueEngine.FreeName(_dir, "VIDEOCD_1", ".bin"));
        Assert.Equal("VIDEOCD_1", RescueEngine.FreeName(Path.Combine(_dir, "missing"), "VIDEOCD_1", ".bin"));
    }
}
