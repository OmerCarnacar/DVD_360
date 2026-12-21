using Dvd360.Core;
using Dvd360.Core.Iso9660;
using Dvd360.Core.Video;

namespace Dvd360.Tests;

/// <summary>One test per bug that was found and fixed in 1.3.5.</summary>
public sealed class BugFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvd360-tests-" + Guid.NewGuid().ToString("N"));
    public BugFixTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string P(string name) => Path.Combine(_dir, name);

    private string BuildIso(string name)
    {
        var root = new BuildNode { Name = "", IsDirectory = true };
        var data = new byte[5000];
        Array.Fill(data, (byte)7);
        root.Children.Add(new BuildNode { Name = "hello world.txt", Length = data.Length, WriteData = s => s.Write(data) });
        IsoBuilder.Write(root, "TEST", P(name));
        return P(name);
    }

    [Fact]
    public async Task A_briefly_locked_map_file_does_not_abort_the_rescue()
    {
        string img = P("disc.iso");
        var dev = new FakeDevice(1000);
        FileStream? scanner = null; // e.g. a virus scanner or a backup program looking at the map
        dev.OnRead = n =>
        {
            if (n == 5) { new SectorMap(1000, 2048).Save(img + ".map"); scanner = new FileStream(img + ".map", FileMode.Open, FileAccess.Read, FileShare.Read); }
            if (n == 10) Thread.Sleep(3200); // a periodic save falls due while the file is held
            if (n == 20) scanner!.Dispose();
        };
        var engine = new RescueEngine(dev, img);
        await engine.RunAsync(CancellationToken.None);
        Assert.Equal(1000, engine.OkSectors);
        Assert.Equal(1000, SectorMap.Load(img + ".map").CountOf(SectorState.Ok));
    }

    [Fact]
    public void A_cancelled_iso_leaves_the_old_file_and_no_half_written_one()
    {
        // a raw CD image, so that Create really writes instead of copying
        string iso = BuildIso("src.iso");
        byte[] user = File.ReadAllBytes(iso);
        using (var bin = File.Create(P("cd.bin")))
            for (int l = 0; l < user.Length / 2048; l++)
            {
                var s = new byte[CdSector.RawSize];
                for (int i = 1; i <= 10; i++) s[i] = 0xFF;
                s[15] = 1;
                user.AsSpan(l * 2048, 2048).CopyTo(s.AsSpan(16));
                bin.Write(s);
            }
        using var img = DiscImage.Open(P("cd.bin"));
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => IsoExport.Create(img, fs, P("new.iso"), null, cts.Token));
        Assert.False(File.Exists(P("new.iso")));

        File.WriteAllText(P("old.iso"), "good copy");
        Assert.ThrowsAny<OperationCanceledException>(() => IsoExport.Create(img, fs, P("old.iso"), null, cts.Token));
        Assert.Equal("good copy", File.ReadAllText(P("old.iso")));

        Assert.Equal(IsoExport.Method.Exact, IsoExport.Create(img, fs, P("new.iso")));
        Assert.Equal(user, File.ReadAllBytes(P("new.iso")));
        Assert.Empty(Directory.GetFiles(_dir, "*.part"));
    }

    [Fact]
    public void Files_are_found_when_only_the_first_volume_descriptor_is_damaged()
    {
        string iso = BuildIso("disc.iso");
        var map = new SectorMap(new FileInfo(iso).Length / 2048, 2048);
        for (long l = 0; l < map.Count; l++) map.Set(l, SectorState.Ok);
        map.Set(16, SectorState.Bad);
        map.Save(iso + ".map");
        using var img = DiscImage.Open(iso);
        var fs = IsoFileSystem.TryOpen(img, out _);
        Assert.NotNull(fs);
        Assert.Equal("hello world.txt", Assert.Single(fs.Files).Name);
    }

    [Theory]
    [InlineData("NUL")]
    [InlineData("aux.txt")]
    [InlineData("Com1.dat")]
    public void Windows_device_names_are_not_used_as_file_names(string name) => Assert.Equal("_" + name, IsoFileSystem.Sanitize(name));

    [Fact]
    public void Ordinary_names_that_start_like_device_names_are_kept() => Assert.Equal("console.txt", IsoFileSystem.Sanitize("console.txt"));

    [Fact]
    public void Last_song_of_an_enhanced_cd_stops_before_the_session_gap()
    {
        var info = new DiscInfo
        {
            IsCd = true, SectorSize = 2352, TotalSectors = 60000,
            Tracks = [new TrackInfo(1, 0, false), new TrackInfo(2, 10000, false), new TrackInfo(3, 41400, true)],
        };
        var t = AudioTracks.Find(info);
        Assert.Equal(2, t.Count);
        Assert.Equal(10000, t[0].EndLba);
        Assert.Equal(30000, t[1].EndLba); // 11,400 sectors of lead-out / lead-in are not music
    }

    [Fact]
    public void An_image_longer_than_its_map_can_still_be_opened()
    {
        string path = P("long.iso");
        File.WriteAllBytes(path, new byte[40 * 2048]);
        var map = new SectorMap(20, 2048);
        for (long l = 0; l < 20; l++) map.Set(l, SectorState.Ok);
        map.Save(path + ".map");
        using var img = DiscImage.Open(path);
        Assert.True(img.IsGood(19));
        Assert.False(img.IsGood(20));
    }

    /// <summary>A stand-in for ffmpeg.exe.</summary>
    private string FakeFfmpeg(string body)
    {
        string cmd = P("ffmpeg.cmd");
        File.WriteAllText(cmd, "@echo off\r\n" + body + "\r\n");
        return cmd;
    }

    [Fact]
    public async Task A_failed_conversion_does_not_leave_a_broken_video_behind()
    {
        string mp4 = P("out.mp4"), mp3 = P("out.mp3");
        string ff = FakeFfmpeg("echo half> \"%~dp0out.mp4\"\r\necho half> \"%~dp0out.mp3\"\r\nexit /b 1");
        await Assert.ThrowsAsync<IOException>(() => VideoConverter.ConvertAsync(ff, new VideoJob { Input = "in.mpg", Output = mp4 }, null, null, default));
        Assert.False(File.Exists(mp4));
        await Assert.ThrowsAsync<IOException>(() => VideoConverter.ConvertAudioAsync(ff, "in.mpg", mp3, AudioFormat.Mp3, default));
        Assert.False(File.Exists(mp3));
    }

    [Fact]
    public async Task A_damaged_video_with_an_absurd_length_is_not_an_error()
    {
        // broken MPEG time stamps can claim up to 26.5 hours
        string ff = FakeFfmpeg("echo   Duration: 26:30:43.50, start: 0.0 1>&2");
        Assert.Equal(26 * 3600 + 30 * 60 + 43.5, await VideoConverter.GetDurationAsync(ff, "in.mpg", default), 2);
    }

    [Fact]
    public void One_month_and_one_day_are_singular_in_english()
    {
        bool tr = CoreText.Turkish;
        try
        {
            CoreText.Turkish = false;
            var now = new DateTime(2026, 11, 25, 12, 0, 0);
            Assert.Equal("1 day ago", CoreText.Age(new DateTime(2026, 11, 24), now));
            Assert.StartsWith("1 month ago", CoreText.Age(new DateTime(2026, 10, 25), now));
            Assert.StartsWith("1 year ago", CoreText.Age(new DateTime(2025, 11, 25), now));
        }
        finally { CoreText.Turkish = tr; }
    }
}

public sealed class BugFixRound2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvd360-tests-" + Guid.NewGuid().ToString("N"));
    public BugFixRound2Tests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static void Patch(byte[] iso, byte[] id, Action<int> atRecord)
    {
        for (int i = 33; i + id.Length <= iso.Length; i++)
            if (iso.AsSpan(i, id.Length).SequenceEqual(id) && iso[i - 1] == id.Length) atRecord(i - 33);
    }

    [Fact]
    public void A_file_stored_in_several_extents_reads_as_one_file()
    {
        // files over 4 GB are written as several directory records with the "more extents follow" flag;
        // the same layout in miniature: 2 full sectors + 3000 bytes
        var a = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
        var b = Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray();
        var root = new BuildNode { Name = "", IsDirectory = true };
        root.Children.Add(new BuildNode { Name = "part1.bin", Length = a.Length, WriteData = s => s.Write(a) });
        root.Children.Add(new BuildNode { Name = "part2.bin", Length = b.Length, WriteData = s => s.Write(b) });
        string path = Path.Combine(_dir, "multi.iso");
        IsoBuilder.Write(root, "MULTI", path);

        var iso = File.ReadAllBytes(path);
        foreach (var enc in new System.Text.Encoding[] { System.Text.Encoding.ASCII, System.Text.Encoding.BigEndianUnicode })
        {
            bool upper = enc == System.Text.Encoding.ASCII;
            byte[] first = enc.GetBytes(upper ? "PART1.BIN;1" : "part1.bin;1"), second = enc.GetBytes(upper ? "PART2.BIN;1" : "part2.bin;1");
            Patch(iso, first, r => iso[r + 25] |= 0x80);
            Patch(iso, second, r => first.CopyTo(iso, r + 33));
        }
        File.WriteAllBytes(path, iso);

        using var img = DiscImage.Open(path);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        var f = Assert.Single(fs.Files);
        Assert.Equal("part1.bin", f.Name);
        Assert.Equal(7096, f.DataSize);
        var ms = new MemoryStream();
        fs.CopyFile(f, ms);
        Assert.Equal(a.Concat(b).ToArray(), ms.ToArray());
    }

    [Fact]
    public void Lengths_of_an_hour_or_more_show_the_hours()
    {
        Assert.Equal("4:05", CoreText.Duration(TimeSpan.FromSeconds(245)));
        Assert.Equal("1:14:00", CoreText.Duration(TimeSpan.FromMinutes(74)));
    }
}
