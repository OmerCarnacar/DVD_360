using System.IO.Compression;
using System.Text;
using Dvd360.Core;
using Dvd360.Core.Iso9660;
using Dvd360.Core.Udf;

namespace Dvd360.Tests;

/// <summary>Writes small UDF images with the layouts Windows' own writer never makes (used only by the tests).</summary>
internal sealed class UdfImage
{
    public enum Kind { Plain, Sparable, Virtual }

    public const int S = 2048, PartStart = 300, Blocks = 200;
    public const int SparingTable = 270, SparePacket = 520; // sectors
    private readonly Kind _kind;
    private readonly byte[] _d;
    private readonly List<uint> _virtual = [];
    private int _next;
    private readonly List<(string Name, bool Dir, int Icb)> _root = [];
    private readonly int _fsd, _rootIcb;
    public readonly Dictionary<string, byte[]> Expected = new();
    /// <summary>Partition block of each file's record.</summary>
    public readonly Dictionary<string, int> RecordAt = new();

    public UdfImage(Kind kind)
    {
        _kind = kind;
        _d = new byte[(PartStart + Blocks + (kind == Kind.Sparable ? 64 : 1)) * S];
        _next = 32; // blocks 0-31: records, 32 and up: data
        _fsd = Record(); _rootIcb = Record();
    }

    private int _records;
    private int Record() => _records++;
    public int Data(int blocks) { int b = _next; _next += blocks; return b; }
    public static int Lba(int block) => PartStart + block;
    public Span<byte> Block(int block) => _d.AsSpan(Lba(block) * S, S);

    private static void P16(Span<byte> b, int o, int v) => BitConverter.TryWriteBytes(b[o..], (ushort)v);
    private static void P32(Span<byte> b, int o, uint v) => BitConverter.TryWriteBytes(b[o..], v);

    private static void Tag(Span<byte> b, int id, uint location, int length)
    {
        P16(b, 0, id); P16(b, 2, 2); P16(b, 6, 1);
        P16(b, 8, UdfReader.Crc(b.Slice(16, length - 16))); P16(b, 10, length - 16);
        P32(b, 12, location);
        int sum = 0;
        for (int i = 0; i < 16; i++) if (i != 4) sum += b[i];
        b[4] = (byte)sum;
    }

    private static void Text(Span<byte> b, string s) { b[0] = 8; Encoding.Latin1.GetBytes(s).CopyTo(b[1..]); b[^1] = (byte)(s.Length + 1); }
    private static void Id(Span<byte> b, string s, int revision = 0x150) { Encoding.ASCII.GetBytes(s).CopyTo(b[1..]); P16(b, 24, revision); }
    private static void Time(Span<byte> b) { P16(b, 0, 0x1000 | 180); P16(b, 2, 2009); b[4] = 7; b[5] = 15; b[6] = 21; b[7] = 30; b[8] = 5; }
    private static void CharSet(Span<byte> b) => "OSTA Compressed Unicode"u8.CopyTo(b[1..]);

    /// <summary>Partition number (as listed in the volume) that file records live in.</summary>
    private int RecordPart => _kind == Kind.Virtual ? 1 : 0;

    private void LongAd(Span<byte> b, int o, int bytes, int block, int part, int type = 0)
    {
        P32(b, o, (uint)bytes | (uint)type << 30); P32(b, o + 4, (uint)block); P16(b, o + 8, part);
    }

    private void FileEntry(int block, int type, long size, int kind, byte[] ads)
    {
        var b = Block(block);
        P16(b, 20, 4); P16(b, 24, 1); b[27] = (byte)type; P16(b, 34, kind);
        P32(b, 44, 0x14A5); P16(b, 48, 1);
        BitConverter.TryWriteBytes(b[56..], size);
        BitConverter.TryWriteBytes(b[64..], (size + S - 1) / S);
        Time(b[72..]); Time(b[84..]); Time(b[96..]);
        P32(b, 108, 1);
        Id(b[128..], "*DVD 360 test");
        BitConverter.TryWriteBytes(b[160..], block == _rootIcb ? 0L : block + 16L);
        P32(b, 172, (uint)ads.Length);
        ads.CopyTo(b[176..]);
        Tag(b, 261, (uint)block, 176 + ads.Length);
    }

    public static byte[] Pattern(int seed, int length) { var b = new byte[length]; new Random(seed).NextBytes(b); return b; }

    /// <summary>Adds a file whose bytes lie in the given runs (block -1 = a hole). <paramref name="kind"/>: 0 short, 1 long descriptors.</summary>
    public void Add(string name, int kind, params (int Block, int Bytes)[] runs) => Add(name, kind, splitAfter: int.MaxValue, runs);

    public int Add(string name, int kind, int splitAfter, params (int Block, int Bytes)[] runs)
    {
        if (_kind == Kind.Virtual) kind = 1; // short descriptors would point into the virtual partition
        int icb = Record(), size = runs.Sum(r => r.Bytes), at = 0, continued = -1;
        var content = Pattern(icb, size);
        var first = new MemoryStream(); var rest = new MemoryStream();
        for (int i = 0; i < runs.Length; i++)
        {
            var (block, bytes) = runs[i];
            if (block < 0) content.AsSpan(at, bytes).Clear();
            else content.AsSpan(at, bytes).CopyTo(_d.AsSpan(Lba(block) * S));
            at += bytes;
            var ad = new byte[kind == 0 ? 8 : 16];
            if (kind == 0) { P32(ad, 0, (uint)bytes | (block < 0 ? 2u << 30 : 0)); P32(ad, 4, (uint)Math.Max(0, block)); }
            else LongAd(ad, 0, bytes, Math.Max(0, block), 0, block < 0 ? 2 : 0);
            if (i == splitAfter)
            {
                continued = Data(1);
                var link = new byte[ad.Length];
                if (kind == 0) { P32(link, 0, (uint)S | 3u << 30); P32(link, 4, (uint)continued); } else LongAd(link, 0, S, continued, 0, 3);
                first.Write(link);
            }
            (i >= splitAfter ? rest : first).Write(ad);
        }
        if (continued >= 0)
        {
            var b = Block(continued);
            P32(b, 20, (uint)rest.Length);
            rest.ToArray().CopyTo(b[24..]);
            Tag(b, 258, (uint)continued, 24);
        }
        FileEntry(icb, 5, size, kind, first.ToArray());
        _root.Add((name, false, icb));
        Expected[name] = content; RecordAt[name] = icb;
        return continued;
    }

    public void AddEmbedded(string name, byte[] content)
    {
        int icb = Record();
        FileEntry(icb, 5, content.Length, 3, content);
        _root.Add((name, false, icb));
        Expected[name] = content; RecordAt[name] = icb;
    }

    /// <summary>First sector of the root folder's list of names.</summary>
    public int RootData { get; private set; }

    public byte[] Finish()
    {
        // root folder: ".." and the names, padded with deleted records so that the list spans several sectors
        var dir = new MemoryStream();
        void Name(string name, int flags, int icb)
        {
            byte[] id = name.Length == 0 ? [] : [16, .. Encoding.BigEndianUnicode.GetBytes(name)];
            var f = new byte[38 + id.Length + 3 & ~3];
            P16(f, 16, 1); f[18] = (byte)flags; f[19] = (byte)id.Length;
            LongAd(f, 20, S, icb, RecordPart);
            id.CopyTo(f, 38);
            Tag(f, 257, 0, f.Length);
            dir.Write(f);
        }
        Name("", 0x0A, _rootIcb);
        foreach (var (name, isDir, icb) in _root)
        {
            Name(name, isDir ? 2 : 0, icb);
            for (int i = 0; i < 6; i++) Name(new string('x', 100), 4, icb); // deleted
        }
        int blocks = (int)(dir.Length + S - 1) / S, at = Data(blocks);
        RootData = Lba(at);
        dir.ToArray().CopyTo(_d, Lba(at) * S);
        var ad = new byte[16];
        LongAd(ad, 0, (int)dir.Length, at, 0);
        FileEntry(_rootIcb, 4, dir.Length, 1, ad);

        var fsd = Block(_fsd);
        Time(fsd[16..]); P16(fsd, 28, 3); P16(fsd, 30, 3); P32(fsd, 32, 1); P32(fsd, 36, 1);
        CharSet(fsd[48..]); Text(fsd.Slice(112, 128), "TEST"); CharSet(fsd[240..]); Text(fsd.Slice(304, 32), "TEST");
        LongAd(fsd, 400, S, _rootIcb, RecordPart);
        Id(fsd[416..], "*OSTA UDF Compliant");
        Tag(fsd, 256, (uint)_fsd, 512);

        if (_kind == Kind.Virtual) WriteVirtualTable();
        if (_kind == Kind.Sparable) MovePacket();
        for (int i = 0; i < 3; i++) { var v = _d.AsSpan((16 + i) * S); "\0"u8.CopyTo(v); new[] { "BEA01", "NSR02", "TEA01" }[i].Select(c => (byte)c).ToArray().CopyTo(v[1..]); v[6] = 1; }
        Descriptors(32); Descriptors(48);
        Anchor(256);
        if (_kind != Kind.Virtual) Anchor(_d.Length / S - 1);
        return _d;
    }

    private void Anchor(int lba)
    {
        var a = _d.AsSpan(lba * S, S);
        P32(a, 16, 16 * S); P32(a, 20, 32); P32(a, 24, 16 * S); P32(a, 28, 48);
        Tag(a, 2, (uint)lba, 512);
    }

    private void Descriptors(int at)
    {
        var p = _d.AsSpan(at * S, S);
        P32(p, 16, 1); Text(p.Slice(24, 32), "UDFTEST"); P16(p, 56, 1); P16(p, 58, 1); P16(p, 60, 2); P16(p, 62, 2); P32(p, 64, 1); P32(p, 68, 1);
        Text(p.Slice(72, 128), "0123456789ABCDEF"); CharSet(p[200..]); CharSet(p[264..]); Time(p[376..]);
        Tag(p, 1, (uint)at, 512);

        var l = _d.AsSpan((at + 1) * S, S);
        P32(l, 16, 2); CharSet(l[20..]); Text(l.Slice(84, 128), "UDF TEST " + _kind); P32(l, 212, S); Id(l[216..], "*OSTA UDF Compliant");
        LongAd(l, 248, S, _fsd, RecordPart);
        var maps = new MemoryStream();
        if (_kind != Kind.Sparable) maps.Write([1, 6, 1, 0, 0, 0]);
        if (_kind != Kind.Plain)
        {
            var m = new byte[64];
            m[0] = 2; m[1] = 64; P16(m, 36, 1);
            Id(m.AsSpan(4), _kind == Kind.Virtual ? "*UDF Virtual Partition" : "*UDF Sparable Partition");
            if (_kind == Kind.Sparable) { P16(m, 40, 32); m[42] = 1; P32(m, 44, S); P32(m, 48, SparingTable); }
            maps.Write(m);
        }
        P32(l, 264, (uint)maps.Length); P32(l, 268, _kind == Kind.Virtual ? 2u : 1u);
        maps.ToArray().CopyTo(l[440..]);
        Tag(l, 6, (uint)at + 1, 440 + (int)maps.Length);

        var d = _d.AsSpan((at + 2) * S, S);
        P32(d, 16, 3); P16(d, 20, 1); Id(d[24..], "+NSR02"); P32(d, 184, 1); P32(d, 188, PartStart); P32(d, 192, Blocks + 1);
        Tag(d, 5, (uint)at + 2, 512);
        Tag(_d.AsSpan((at + 3) * S, S), 8, (uint)at + 3, 512);
    }

    /// <summary>CD-R: records are found through a table at the very end. Here they were all "moved" by 100 blocks.</summary>
    private void WriteVirtualTable()
    {
        for (int i = 0; i < _records; i++)
        {
            Block(i).CopyTo(Block(100 + i));
            Block(i).Clear();
            _virtual.Add((uint)(100 + i));
        }
        int data = Data(1), last = Blocks;
        var t = new byte[_virtual.Count * 4 + 36];
        for (int i = 0; i < _virtual.Count; i++) P32(t, 4 * i, _virtual[i]);
        Id(t.AsSpan(_virtual.Count * 4), "*UDF Virtual Alloc Tbl");
        P32(t, t.Length - 4, uint.MaxValue);
        t.CopyTo(Block(data));
        var ad = new byte[8];
        P32(ad, 0, (uint)t.Length); P32(ad, 4, (uint)data);
        FileEntry(last, 0, t.Length, 0, ad);
    }

    /// <summary>CD-RW: the packet with the first data blocks (32-63) was moved to a spare place.</summary>
    private void MovePacket()
    {
        var from = _d.AsSpan(Lba(32) * S, 32 * S);
        from.CopyTo(_d.AsSpan(SparePacket * S));
        from.Fill(0xEE);
        var t = _d.AsSpan(SparingTable * S, S);
        Id(t[16..], "*UDF Sparing Table");
        P16(t, 48, 2); P32(t, 52, 1);
        P32(t, 56, 32); P32(t, 60, SparePacket);
        P32(t, 64, uint.MaxValue); P32(t, 68, SparePacket + 32); // a free spare
        Tag(t, 0, SparingTable, 72);
    }

    public static UdfImage Sample(Kind kind)
    {
        var u = new UdfImage(kind);
        u.AddEmbedded("gömülü.txt", Encoding.UTF8.GetBytes("kaydın içinde duran küçük dosya"));
        int a = u.Data(4), _ = u.Data(1), b = u.Data(3), c = u.Data(2);
        u.Add("scattered.bin", 0, (c, 2 * S), (a, 4 * S), (b, 2 * S + 77));
        u.Add("hole.bin", 1, (u.Data(1), S), (-1, 3 * S), (u.Data(1), 500));
        int e = u.Data(6);
        u.Continuation = u.Add("continued.bin", 1, 2, (e + 5, S), (e + 3, S), (e + 1, S), (e, 900));
        int f = u.Data(4);
        u.Add("joined.bin", 0, (f, 2 * S), (f + 2, S + 9));
        u.AddEmbedded("empty.txt", []);
        return u;
    }

    public int Continuation;
}

public sealed class UdfTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvd360-tests-" + Guid.NewGuid().ToString("N"));
    public UdfTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Opens the image as a rescue would leave it: with the given sectors unreadable (and zeroed).</summary>
    private DiscImage Open(byte[] data, params int[] bad)
    {
        string path = Path.Combine(_dir, "udf.iso");
        var d = (byte[])data.Clone();
        var map = new SectorMap(d.Length / 2048, 2048);
        for (int i = 0; i < map.Count; i++) map.Set(i, SectorState.Ok);
        foreach (int lba in bad) { map.Set(lba, SectorState.Bad); d.AsSpan(lba * 2048, 2048).Clear(); }
        File.WriteAllBytes(path, d);
        map.Save(path + ".map");
        return DiscImage.Open(path);
    }

    private static byte[] Read(IsoFileSystem fs, string name)
    {
        var ms = new MemoryStream();
        fs.CopyFile(fs.Find(name)!, ms);
        return ms.ToArray();
    }

    private static void AssertAllIntact(UdfImage u, IsoFileSystem fs)
    {
        Assert.Equal(u.Expected.Keys.Order(), fs.Files.Select(f => f.Name).Order());
        foreach (var (name, content) in u.Expected)
        {
            Assert.Equal(content, Read(fs, name));
            Assert.Equal(0, fs.Find(name)!.BadSectors);
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void Files_are_read_from_every_kind_of_partition(int kind)
    {
        var u = UdfImage.Sample((UdfImage.Kind)kind);
        byte[] data = u.Finish();
        if (Environment.GetEnvironmentVariable("DVD360_UDF_OUT") is { Length: > 0 } dir) // to check them with another reader
        {
            string to = Path.Combine(dir, ((UdfImage.Kind)kind).ToString());
            Directory.CreateDirectory(to);
            File.WriteAllBytes(to + ".iso", data);
            foreach (var (n, c) in u.Expected) File.WriteAllBytes(Path.Combine(to, n), c);
        }
        using var img = Open(data);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        Assert.True(fs.IsUdf);
        Assert.Equal("UDF TEST " + (UdfImage.Kind)kind, fs.VolumeId);
        AssertAllIntact(u, fs);
        Assert.Equal(new DateTimeOffset(2009, 7, 15, 21, 30, 5, TimeSpan.FromHours(3)).LocalDateTime, fs.Find("hole.bin")!.Modified);
        Assert.Equal(3, fs.Find("scattered.bin")!.Ranges.Count);
        Assert.Single(fs.Find("joined.bin")!.Ranges); // two descriptors, one piece
        if (kind == 0) Assert.Equal(2, fs.Find("hole.bin")!.Ranges.Count); // a hole takes no sectors
    }

    [Theory]
    [InlineData("udf102.iso.gz", 0x102)]
    [InlineData("udf250.iso.gz", 0x250)]
    public void Images_written_by_Windows_are_read(string fixture, int revision)
    {
        byte[] data = Fixture(fixture);
        using var img = Open(data);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        Assert.True(fs.IsUdf, revision.ToString("X"));
        Assert.Equal("UDF_TEST", fs.VolumeId);
        Assert.Equal(5, fs.Files.Count());
        Assert.Equal("Merhaba UDF şğıİöç\n", Encoding.UTF8.GetString(Read(fs, "OKUBENI.txt")));
        Assert.Equal(Enumerable.Range(0, 5120).Select(i => (byte)i), Read(fs, @"Klasör ğüş\alt\日本語.bin"));
        Assert.Empty(Read(fs, "bos.dat"));
        Assert.Contains(fs.Files, f => f.Name.Length > 100);
    }

    private static byte[] Fixture(string name)
    {
        using var gz = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)), CompressionMode.Decompress);
        var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void The_metadata_mirror_is_used_when_the_folders_are_unreadable()
    {
        byte[] data = Fixture("udf250.iso.gz");
        string[] names;
        List<(long Start, long Count)> used;
        using (var ok = Open(data))
        {
            var fs = IsoFileSystem.TryOpen(ok, out _)!;
            names = fs.Files.Select(f => f.FullPath).ToArray();
            used = fs.MetadataRanges().ToList();
        }
        // every sector of the folder tree itself (not the anchor, the descriptors and the two metadata file records)
        var root = used.SelectMany(r => Enumerable.Range((int)r.Start, (int)r.Count)).Where(l => l > 256 && BitConverter.ToUInt16(data, l * 2048) is 256 or 257 or 261 or 266 && data[l * 2048 + 27] is not (250 or 251)).ToArray();
        Assert.NotEmpty(root);
        using var img = Open(data, root);
        var damaged = IsoFileSystem.TryOpen(img, out _);
        Assert.NotNull(damaged);
        Assert.Equal(names, damaged.Files.Select(f => f.FullPath));
        Assert.Equal("Merhaba UDF şğıİöç\n", Encoding.UTF8.GetString(Read(damaged, "OKUBENI.txt")));
    }

    [Theory]
    [InlineData(new[] { 256 })]                    // first anchor
    [InlineData(new[] { 256, 500 })]               // both anchors
    [InlineData(new[] { 32, 33, 34 })]             // main descriptors, the reserve is intact
    [InlineData(new[] { 33, 50 })]                 // each copy is damaged in another place
    [InlineData(new[] { 256, 500, 32, 33, 34 })]
    [InlineData(new[] { UdfImage.PartStart })]     // the record that names the root folder
    public void Files_are_found_although_sectors_of_the_volume_structure_are_lost(int[] bad)
    {
        var u = UdfImage.Sample(UdfImage.Kind.Plain);
        using var img = Open(u.Finish(), bad);
        var fs = IsoFileSystem.TryOpen(img, out string error);
        Assert.True(fs != null, error);
        AssertAllIntact(u, fs);
    }

    [Fact]
    public void A_damaged_folder_sector_costs_only_the_names_in_it()
    {
        var u = UdfImage.Sample(UdfImage.Kind.Plain);
        byte[] data = u.Finish();
        using var img = Open(data, u.RootData + 1);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        var names = fs.Files.Select(f => f.Name).ToList();
        Assert.InRange(names.Count, 2, u.Expected.Count - 1);
        Assert.NotEmpty(fs.Warnings);
        Assert.Contains("empty.txt", names); // it comes after the hole
        foreach (string n in names) Assert.Equal(u.Expected[n], Read(fs, n));
    }

    [Fact]
    public void A_file_whose_record_is_lost_is_listed_as_damaged()
    {
        var u = UdfImage.Sample(UdfImage.Kind.Plain);
        int at = UdfImage.Lba(u.RecordAt["joined.bin"]);
        using var img = Open(u.Finish(), at);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        var f = fs.Find("joined.bin")!;
        Assert.True(f.BadSectors > 0);
        Assert.Contains((at, 1L), f.Ranges);           // so picking it reads the right sector again
        Assert.Contains(fs.MetadataRanges(), r => r.Start <= at && at < r.Start + r.Count);
        Assert.Equal(u.Expected.Count, fs.Files.Count());
    }

    [Fact]
    public void A_lost_piece_of_the_extent_list_keeps_the_size_and_marks_the_file()
    {
        var u = UdfImage.Sample(UdfImage.Kind.Plain);
        using var img = Open(u.Finish(), UdfImage.Lba(u.Continuation));
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        var f = fs.Find("continued.bin")!;
        byte[] want = u.Expected["continued.bin"], got = Read(fs, "continued.bin");
        Assert.True(f.BadSectors > 0);
        Assert.Equal(want.Length, got.Length);
        Assert.Equal(want[..4096], got[..4096]);
        Assert.All(got[4096..], x => Assert.Equal(0, x));
    }

    [Fact]
    public void Damaged_data_is_counted_in_scattered_files()
    {
        var u = UdfImage.Sample(UdfImage.Kind.Plain);
        byte[] data = u.Finish();
        long second;
        using (var ok = Open(data)) second = IsoFileSystem.TryOpen(ok, out _)!.Find("scattered.bin")!.Ranges[1].Start;
        using var img = Open(data, (int)second);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        Assert.Equal(1, fs.Find("scattered.bin")!.BadSectors);
        Assert.Equal((8L, 1L, 0L, 0L), img.Map!.Summarize(fs.Find("scattered.bin")!.Ranges));
        Assert.Equal(1, fs.Files.Count(f => f.BadSectors > 0));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void Rescuing_only_picked_files_and_the_metadata_is_enough_to_find_them(int kind)
    {
        var u = UdfImage.Sample((UdfImage.Kind)kind);
        byte[] data = u.Finish();
        HashSet<int> wanted;
        using (var all = Open(data))
        {
            var fs = IsoFileSystem.TryOpen(all, out _)!;
            wanted = fs.Find("scattered.bin")!.Ranges.Concat(fs.MetadataRanges()).SelectMany(r => Enumerable.Range((int)r.Start, (int)r.Count)).ToHashSet();
        }
        using var img = Open(data, Enumerable.Range(0, data.Length / 2048).Where(i => !wanted.Contains(i)).ToArray());
        var part = IsoFileSystem.TryOpen(img, out _)!;
        Assert.Equal(u.Expected["scattered.bin"], Read(part, "scattered.bin"));
        Assert.Equal(0, part.Find("scattered.bin")!.BadSectors);
    }

    [Fact]
    public void Random_damage_and_garbage_never_crash_or_hang_the_reader()
    {
        var sources = new[] { UdfImage.Sample(UdfImage.Kind.Plain).Finish(), UdfImage.Sample(UdfImage.Kind.Virtual).Finish(), UdfImage.Sample(UdfImage.Kind.Sparable).Finish() };
        var rnd = new Random(360);
        for (int i = 0; i < 300; i++)
        {
            var d = (byte[])sources[i % 3].Clone();
            for (int k = rnd.Next(1, 60); k > 0; k--)
            {
                int lba = rnd.Next(4) == 0 ? rnd.Next(16, 300) : rnd.Next(300, 345), o = lba * 2048;
                d[o + rnd.Next(600)] = (byte)rnd.Next(256);
                if (rnd.Next(2) == 0) Retag(d.AsSpan(o, 2048)); // valid checksums, senseless contents
            }
            using var img = Open(d);
            var fs = IsoFileSystem.TryOpen(img, out _);
            if (fs == null) continue;
            foreach (var f in fs.Files)
            {
                Assert.True(f.DataSize >= 0);
                fs.CopyFile(f, Stream.Null, 1 << 20);
            }
        }
    }

    private static void Retag(Span<byte> b)
    {
        int len = BitConverter.ToUInt16(b[10..]);
        if (len > 2032) return;
        BitConverter.TryWriteBytes(b[8..], UdfReader.Crc(b.Slice(16, len)));
        int sum = 0;
        for (int i = 0; i < 16; i++) if (i != 4) sum += b[i];
        b[4] = (byte)sum;
    }

    [Fact]
    public void A_disc_with_both_file_systems_still_uses_the_ordinary_one()
    {
        var root = new BuildNode { Name = "", IsDirectory = true };
        for (int i = 0; i < 5; i++) root.Children.Add(new BuildNode { Name = $"{i}.txt", Length = 3, WriteData = s => s.Write("abc"u8) });
        string iso = Path.Combine(_dir, "plain.iso");
        IsoBuilder.Write(root, "PLAIN", iso);
        using var img = DiscImage.Open(iso);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        Assert.False(fs.IsUdf);
        Assert.Equal(5, fs.Files.Count());
    }

    [Fact]
    public void A_note_that_the_disc_is_udf_does_not_hide_its_files()
    {
        // ISO 9660 with one README file on the same disc as a full UDF file system
        var root = new BuildNode { Name = "", IsDirectory = true };
        root.Children.Add(new BuildNode { Name = "README.TXT", Length = 3, WriteData = s => s.Write("udf"u8) });
        string iso = Path.Combine(_dir, "note.iso");
        IsoBuilder.Write(root, "NOTE", iso);
        byte[] note = File.ReadAllBytes(iso);
        Assert.True(note.Length < 32 * 2048);
        var u = UdfImage.Sample(UdfImage.Kind.Plain);
        byte[] data = u.Finish();
        note.AsSpan(16 * 2048).CopyTo(data.AsSpan(16 * 2048));
        using var img = Open(data);
        var fs = IsoFileSystem.TryOpen(img, out _)!;
        Assert.True(fs.IsUdf);
        AssertAllIntact(u, fs);
    }
}
