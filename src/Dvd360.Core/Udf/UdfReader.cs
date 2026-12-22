using System.Buffers.Binary;
using System.Text;
using Dvd360.Core.Iso9660;

namespace Dvd360.Core.Udf;

/// <summary>
/// Reads the UDF file system (ECMA-167 / OSTA UDF 1.02 – 2.60) of a possibly damaged disc or image: DVDs, Blu-rays and
/// packet-written CD-R/RW. It only finds the files; <see cref="IsoFileSystem"/> then lists and extracts them like
/// those of an ISO 9660 disc. Copies the disc keeps of its own structures (reserve descriptors, metadata mirror) are
/// used when the first one is unreadable.
/// </summary>
internal sealed class UdfReader
{
    private const int S = 2048;
    private const int MaxLiveFailures = 25;

    private readonly ISectorSource _src;
    private readonly byte[] _buf = new byte[CdSector.RawSize];
    private readonly SortedSet<long> _touched = new();
    private readonly List<Partition> _parts = new();
    private int _liveFailures;

    private UdfReader(ISectorSource src) => _src = src;

    public IsoEntry Root { get; private set; } = new() { Name = "", IsDirectory = true };
    public string VolumeId { get; private set; } = "";
    public DateTime? Created { get; private set; }
    public List<string> Warnings { get; } = new();

    /// <summary>Every sector that was needed (or wanted) to find the files, as ranges.</summary>
    public List<(long Start, long Count)> MetadataRanges()
    {
        var list = new List<(long Start, long Count)>();
        foreach (long s in _touched)
        {
            if (list.Count > 0 && list[^1].Start + list[^1].Count == s) list[^1] = (list[^1].Start, list[^1].Count + 1);
            else list.Add((s, 1));
        }
        return list;
    }

    public static UdfReader? TryOpen(ISectorSource src)
    {
        var tracks = src.Info.Tracks;
        if (tracks.Count > 0 && !tracks.Any(t => t.IsData)) return null; // audio CD
        var starts = tracks.Where(t => t.IsData).Select(t => t.StartLba).Append(0).Distinct().OrderByDescending(x => x);
        var r = new UdfReader(src);
        return r.OpenVolume(starts.ToList()) ? r : null;
    }

    // ---------------------------------------------------------------- sectors and descriptors

    private byte[]? Sector(long lba)
    {
        if (lba < 0 || lba >= _src.SectorCount) return null;
        // On a live disc every unreadable sector costs seconds; the list may stay incomplete until the rescue is done.
        if (!_src.KnowsDamage && _liveFailures >= MaxLiveFailures) return null;
        _touched.Add(lba);
        if (!_src.IsGood(lba)) { _liveFailures++; return null; }
        _src.ReadUserData(lba, _buf, SectorKind.Mode2Form1);
        return _buf.AsSpan(0, S).ToArray();
    }

    private static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
    private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));

    internal static ushort Crc(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (byte d in data)
        {
            crc ^= d << 8;
            for (int i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1;
        }
        return (ushort)crc;
    }

    /// <summary>Tag identifier, or -1 if the 16 byte tag at <paramref name="o"/> is not a valid one.</summary>
    private static int Tag(byte[] b, int o = 0, bool checkCrc = true)
    {
        if (o + 16 > b.Length) return -1;
        int sum = 0;
        for (int i = 0; i < 16; i++) if (i != 4) sum += b[o + i];
        int id = U16(b, o);
        if ((byte)sum != b[o + 4] || id == 0) return -1;
        int len = U16(b, o + 10);
        if (checkCrc && len > 0 && (o + 16 + len > b.Length || Crc(b.AsSpan(o + 16, len)) != U16(b, o + 8))) return -1;
        return id;
    }

    // ---------------------------------------------------------------- volume

    private sealed class Volume
    {
        public byte[]? Primary, Logical;
        public readonly Dictionary<int, byte[]> Partitions = new();
        public bool Complete => Logical != null && Partitions.Count > 0;

        public void Add(int tag, byte[] d)
        {
            static bool Newer(byte[] d, byte[]? old) => old == null || U32(d, 16) >= U32(old, 16);
            if (tag == 1 && Newer(d, Primary)) Primary = d;
            else if (tag == 6 && Newer(d, Logical)) Logical = d;
            else if (tag == 5 && Newer(d, Partitions.GetValueOrDefault(U16(d, 22)))) Partitions[U16(d, 22)] = d;
        }
    }

    private bool OpenVolume(List<long> starts)
    {
        long n = _src.SectorCount;
        var anchors = starts.Select(s => s + 256).Concat([n - 1, n - 257, 512]).Distinct();
        foreach (long a in anchors)
        {
            if (Sector(a) is not { } d || Tag(d) != 2) continue;
            var vol = new Volume();
            ReadSequence(U32(d, 20), U32(d, 16), vol);
            if (!vol.Complete || vol.Primary == null) ReadSequence(U32(d, 28), U32(d, 24), vol);
            if (vol.Complete && OpenFileSet(vol)) return true;
        }
        if (!_src.KnowsDamage) return false;
        // All anchors lost: the descriptors themselves are near the start of the disc and say where they belong.
        foreach (long start in starts)
        {
            var vol = new Volume();
            for (long lba = start + 16; lba < start + 1024 && lba < n; lba++)
                if (Sector(lba) is { } d && Tag(d) is var t and (1 or 5 or 6) && U32(d, 12) == lba) vol.Add(t, d);
            if (vol.Complete && OpenFileSet(vol)) return true;
        }
        return false;
    }

    private void ReadSequence(long lba, long bytes, Volume vol)
    {
        for (int jumps = 0, i = 0; jumps < 8 && i < Math.Min(bytes / S, 256); i++)
        {
            if (Sector(lba + i) is not { } d) continue;
            int tag = Tag(d);
            if (tag == 8) return;
            if (tag == 3) { bytes = U32(d, 20); lba = U32(d, 24); i = -1; jumps++; continue; } // continues elsewhere
            if (tag > 0) vol.Add(tag, d);
        }
    }

    private bool OpenFileSet(Volume vol)
    {
        var lvd = vol.Logical!;
        if (U32(lvd, 212) != S) return false; // optical discs always use 2048-byte blocks
        _parts.Clear();
        int count = (int)Math.Min(U32(lvd, 268), 16), pos = 440;
        for (int i = 0; i < count && pos + 6 <= S; i++)
        {
            int len = lvd[pos + 1];
            if (len < 6 || pos + len > S) break;
            _parts.Add(OpenPartition(lvd.AsSpan(pos, len).ToArray(), vol));
            pos += len;
        }
        if (_parts.Count == 0) return false;

        VolumeId = DString(lvd.AsSpan(84, 128));
        if (VolumeId.Length == 0 && vol.Primary != null) VolumeId = DString(vol.Primary.AsSpan(24, 32));
        if (vol.Primary != null) Created = Date(vol.Primary, 376);

        var set = ReadAd(lvd, 248);
        Node? root = null;
        if (Block(set.Part, set.Block) is { } fsd && Tag(fsd) == 256) root = OpenNode(ReadAd(fsd, 400));
        if (root is not { IsDirectory: true } && _src.KnowsDamage)
        {
            // The one sector that names the root folder is lost; the root is the folder with unique ID 0, close by.
            root = null;
            for (long b = set.Block; b < set.Block + 512 && root == null; b++)
                if (Block(set.Part, b) is { } d && Tag(d) is var t and (261 or 266) && d[27] == 4 && BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(t == 261 ? 160 : 200)) == 0)
                    root = OpenNode(new Ad(0, set.Part, b, S));
        }
        if (root is not { IsDirectory: true }) return false;
        ReadTree(root);
        if (!_src.KnowsDamage && _liveFailures >= MaxLiveFailures) Warnings.Add("Many unreadable sectors: the file list may be incomplete until the disc has been rescued.");
        return true;
    }

    // ---------------------------------------------------------------- partitions

    /// <summary>Turns a block number inside a partition into a sector on the disc.</summary>
    private sealed class Partition
    {
        public long Start = -1;
        /// <summary>CD-R: block -> real block.</summary>
        public uint[]? Virtual;
        /// <summary>CD-RW: packets that were moved because the original place wore out.</summary>
        public Dictionary<long, long>? Spared;
        public int PacketLength = 32;
        /// <summary>UDF 2.50+: all folders and file records live in one file, usually with a mirror.</summary>
        public List<FilePiece>? Metadata, Mirror;

        /// <summary>Sector and how many blocks follow it without a break; sector -1 = unknown.</summary>
        public (long Lba, long Run) Locate(long block, bool mirror = false)
        {
            if (Metadata != null || Mirror != null)
            {
                long at = 0;
                foreach (var p in (mirror ? Mirror : Metadata) ?? [])
                {
                    long n = (p.Bytes + S - 1) / S;
                    if (block < at + n) return (p.Lba < 0 ? -1 : p.Lba + block - at, at + n - block);
                    at += n;
                }
                return (-1, 1);
            }
            if (Start < 0) return (-1, 1);
            if (Virtual != null)
                return (block < Virtual.Length && Virtual[block] != uint.MaxValue ? Start + Virtual[block] : -1, 1);
            if (Spared != null)
            {
                long inPacket = block % PacketLength;
                return (Spared.TryGetValue(block - inPacket, out long moved) ? moved + inPacket : Start + block, PacketLength - inPacket);
            }
            return (Start + block, long.MaxValue / S);
        }
    }

    private Partition OpenPartition(byte[] map, Volume vol)
    {
        Partition Plain(int number) => new() { Start = vol.Partitions.TryGetValue(number, out var pd) ? U32(pd, 188) : -1 };
        if (map[0] == 1) return Plain(U16(map, 4));
        if (map[0] != 2 || map.Length < 64) return new Partition();
        var p = Plain(U16(map, 38));
        string id = Encoding.ASCII.GetString(map, 5, 23).TrimEnd('\0', ' ');
        if (id == "*UDF Virtual Partition")
        {
            p.Virtual = ReadVirtualTable(p.Start) ?? [];
            if (p.Virtual.Length == 0) Warnings.Add("The allocation table at the end of the disc could not be read; files cannot be located.");
        }
        else if (id == "*UDF Sparable Partition")
        {
            p.PacketLength = Math.Max(1, (int)U16(map, 40));
            p.Spared = new();
            for (int i = 0; i < Math.Min(map[42], (byte)4); i++)
                if (ReadSparingTable(U32(map, 48 + 4 * i), U32(map, 44), p.Spared)) break;
        }
        else if (id == "*UDF Metadata Partition")
        {
            p.Metadata = ReadMetadataFile(p.Start, U32(map, 40));
            p.Mirror = ReadMetadataFile(p.Start, U32(map, 44));
            if (p.Metadata == null && p.Mirror == null) p.Start = -1;
        }
        return p;
    }

    /// <summary>The physical partition while its special files are read; allocation descriptors call it partition -1.</summary>
    private Partition? _plain;

    private List<FilePiece>? ReadMetadataFile(long start, uint block)
    {
        if (start < 0 || block == uint.MaxValue) return null;
        _plain = new Partition { Start = start };
        var node = OpenNode(new Ad(0, -1, block, S));
        return node is { Lost: false } ? node.Pieces : null;
    }

    private uint[]? ReadVirtualTable(long start)
    {
        if (start < 0) return null;
        _plain = new Partition { Start = start };
        int failures = _liveFailures;
        // It is the last thing written; unreadable run-out blocks may follow it.
        for (long lba = _src.SectorCount - 1, tries = 0; lba > start && tries < 200; lba--, tries++)
        {
            if (!_src.KnowsDamage && _liveFailures - failures > 6) break;
            if (Sector(lba) is not { } d || Tag(d) is not (261 or 266) || d[27] is not (0 or 248) || U32(d, 12) != lba - start) continue;
            if (OpenNode(new Ad(0, -1, lba - start, S)) is not { Lost: false } node) continue;
            var (data, bad) = ReadAll(node, 64 << 20);
            if (bad > 0) continue;
            int from, to = data.Length;
            if (d[27] == 248) from = data.Length >= 152 ? U16(data, 0) : to;
            else
            {
                if (to < 36 || !Encoding.ASCII.GetString(data, to - 35, 22).StartsWith("*UDF Virtual Alloc Tbl")) continue;
                from = 0; to -= 36;
            }
            if (from >= to) continue;
            var table = new uint[(to - from) / 4];
            for (int i = 0; i < table.Length; i++) table[i] = U32(data, from + 4 * i);
            _liveFailures = failures;
            return table;
        }
        _liveFailures = failures;
        return null;
    }

    private bool ReadSparingTable(long lba, long bytes, Dictionary<long, long> moved)
    {
        var data = new byte[Math.Clamp((bytes + S - 1) / S, 1, 64) * S];
        for (int i = 0; i < data.Length / S; i++)
        {
            if (Sector(lba + i) is { } d) d.CopyTo(data, i * S);
            else if (i == 0) return false;
        }
        if (Tag(data, 0, checkCrc: false) < 0 && U16(data, 0) != 0 || !Encoding.ASCII.GetString(data, 17, 18).StartsWith("*UDF Sparing Table")) return false;
        int n = Math.Min(U16(data, 48), (data.Length - 56) / 8);
        for (int i = 0; i < n; i++)
        {
            uint from = U32(data, 56 + 8 * i), to = U32(data, 60 + 8 * i);
            if (from < 0xFFFFFFF0) moved[from] = to; // above that: free or defective spare packets
        }
        return true;
    }

    private Partition? PartitionAt(int part) => part == -1 ? _plain : part >= 0 && part < _parts.Count ? _parts[part] : null;

    private byte[]? Block(int part, long block)
    {
        if (PartitionAt(part) is not { } p) return null;
        long lba = p.Locate(block).Lba;
        var d = lba < 0 ? null : Sector(lba);
        if (d != null || p.Mirror == null) return d;
        long other = p.Locate(block, mirror: true).Lba;
        return other < 0 || other == lba ? null : Sector(other);
    }

    // ---------------------------------------------------------------- files and folders

    /// <summary>Allocation descriptor. Type 0 = recorded, 1 and 2 = a hole that reads as zeros.</summary>
    private readonly record struct Ad(int Type, int Part, long Block, long Bytes);

    private static Ad ReadAd(byte[] b, int o) => new((int)(U32(b, o) >> 30), U16(b, o + 8), U32(b, o + 4), U32(b, o) & 0x3FFFFFFF);

    private sealed class Node
    {
        public int FileType;
        public bool IsDirectory => FileType == 4;
        public long Size;
        public DateTime? Modified;
        public byte[]? Inline;
        public List<Ad> Ads = new();
        public List<FilePiece> Pieces = new();
        /// <summary>Part of the list of the file's places on the disc is missing.</summary>
        public bool Lost;
        public List<long> LostAt = new();
        /// <summary>Sector of the file's own record.</summary>
        public long Lba;
    }

    private Node? OpenNode(Ad icb)
    {
        if (Block(icb.Part, icb.Block) is not { } d || Tag(d) is not (261 or 266)) return null;
        bool ext = Tag(d) == 266;
        int flags = U16(d, 34), adStart = (ext ? 216 : 176);
        long eaLen = U32(d, ext ? 208 : 168), adLen = U32(d, ext ? 212 : 172);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(56));
        if (adStart + eaLen + adLen > S || size > long.MaxValue) return null;
        var n = new Node { FileType = d[27], Size = (long)size, Modified = Date(d, ext ? 92 : 84), Lba = PartitionAt(icb.Part)!.Locate(icb.Block).Lba };
        adStart += (int)eaLen;
        int kind = flags & 7;
        if (kind == 3)
        {
            n.Size = Math.Min(n.Size, adLen);
            n.Inline = d.AsSpan(adStart, (int)n.Size).ToArray();
            return n;
        }
        ReadAds(n, d, adStart, (int)adLen, kind, icb.Part);

        long left = n.Size;
        foreach (var ad in n.Ads)
        {
            long bytes = Math.Min(ad.Bytes, left);
            left -= bytes;
            if (ad.Type != 0) { AddPiece(n, FilePiece.Hole, bytes); continue; }
            for (long block = ad.Block; bytes > 0;)
            {
                var (lba, run) = PartitionAt(ad.Part)?.Locate(block) ?? (-1, long.MaxValue / S);
                long part = Math.Min(bytes, run * S);
                AddPiece(n, lba < 0 ? FilePiece.Missing : lba, part);
                if (lba < 0) n.Lost = true;
                bytes -= part;
                block += run;
            }
        }
        if (left > 0)
        {
            // The rest of the list is unreadable: keep the size right and say that data is missing.
            // No file is larger than its disc, so a senseless size does not fill the hard disk with zeros.
            n.Lost = true;
            left = Math.Min(left, _src.SectorCount * S);
            n.Size = n.Pieces.Sum(p => p.Bytes) + left;
            AddPiece(n, FilePiece.Missing, left);
        }
        return n;
    }

    private static void AddPiece(Node n, long lba, long bytes)
    {
        if (bytes <= 0) return;
        if (n.Pieces.Count > 0 && n.Pieces[^1] is var last && last.Bytes % S == 0 && (lba < 0 ? last.Lba == lba : last.Lba >= 0 && last.Lba + last.Bytes / S == lba))
            n.Pieces[^1] = last with { Bytes = last.Bytes + bytes };
        else n.Pieces.Add(new FilePiece(lba, bytes));
    }

    private void ReadAds(Node n, byte[] d, int pos, int length, int kind, int part)
    {
        var seen = new HashSet<(int, long)>();
        int step = kind switch { 0 => 8, 1 => 16, 2 => 20, _ => 0 };
        if (step == 0) { n.Lost = true; return; }
        for (int end = pos + length; pos + step <= end;)
        {
            var ad = kind switch
            {
                0 => new Ad((int)(U32(d, pos) >> 30), part, U32(d, pos + 4), U32(d, pos) & 0x3FFFFFFF),
                1 => ReadAd(d, pos),
                _ => new Ad((int)(U32(d, pos) >> 30), U16(d, pos + 16), U32(d, pos + 12), U32(d, pos) & 0x3FFFFFFF),
            };
            pos += step;
            if (ad.Bytes == 0) return;
            if (ad.Type != 3) { n.Ads.Add(ad); continue; }
            // the list continues in another block
            if (!seen.Add((ad.Part, ad.Block))) return;
            if (Block(ad.Part, ad.Block) is not { } next || Tag(next, 0, checkCrc: false) != 258)
            {
                if (PartitionAt(ad.Part)?.Locate(ad.Block).Lba is { } at and >= 0) n.LostAt.Add(at);
                return;
            }
            d = next;
            part = kind == 0 ? ad.Part : part;
            pos = 24;
            end = (int)Math.Min(S, 24 + (long)U32(d, 20));
        }
    }

    /// <summary>A folder's (or table's) whole content; unreadable blocks become zeros and are counted.</summary>
    private (byte[] Data, int Bad) ReadAll(Node n, long max)
    {
        if (n.Inline != null) return (n.Inline, 0);
        var data = new byte[Math.Min(n.Size, max)];
        int bad = n.Lost ? 1 : 0;
        long at = 0;
        foreach (var ad in n.Ads)
        {
            for (long i = 0; i * S < ad.Bytes && at + i * S < data.Length; i++)
            {
                if (ad.Type != 0) continue;
                long to = at + i * S;
                if (Block(ad.Part, ad.Block + i) is { } b) b.AsSpan(0, (int)Math.Min(S, data.Length - to)).CopyTo(data.AsSpan((int)to));
                else bad++;
            }
            at += ad.Bytes;
        }
        return (data, bad);
    }

    private void ReadTree(Node rootNode)
    {
        Root = new IsoEntry { Name = "", IsDirectory = true, Extent = rootNode.Lba, Modified = rootNode.Modified };
        var visited = new HashSet<long>();
        var stack = new Stack<(IsoEntry Entry, Node Node, int Depth)>();
        stack.Push((Root, rootNode, 0));
        while (stack.Count > 0)
        {
            var (dir, node, depth) = stack.Pop();
            if (depth > 64 || !visited.Add(node.Lba)) continue;
            var (data, bad) = ReadAll(node, 64 << 20);
            if (bad > 0) Warnings.Add($"Folder \"{dir.FullPath}\" is damaged; some names may be missing.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawName, isDir, icb) in Names(data, damaged: bad > 0))
            {
                string name = IsoFileSystem.UniqueName(IsoFileSystem.Sanitize(rawName), names);
                var child = OpenNode(icb);
                if (child == null)
                {
                    // Its record is unreadable: show it, as damaged, so that it can be picked and tried again.
                    long at = PartitionAt(icb.Part)?.Locate(icb.Block).Lba ?? -1;
                    Warnings.Add($"The record of \"{name}\" is damaged; its place on the disc is unknown.");
                    dir.Children.Add(new IsoEntry
                    {
                        Name = name, IsDirectory = isDir, Parent = dir, Extent = at,
                        Pieces = isDir ? null : [], LostAt = at >= 0 ? [at] : [], HasLostData = !isDir,
                    });
                    continue;
                }
                if (!child.IsDirectory && child.FileType is not (0 or 5 or 249)) continue; // links, devices, system files
                var e = new IsoEntry
                {
                    Name = name, IsDirectory = child.IsDirectory, Parent = dir, Modified = child.Modified,
                    Extent = child.IsDirectory || child.Inline != null ? child.Lba : child.Pieces.FirstOrDefault(p => p.Lba >= 0, new FilePiece(child.Lba, 0)).Lba,
                    RecordedSize = child.IsDirectory ? 0 : child.Size,
                    Pieces = child.IsDirectory ? null : child.Inline != null ? [] : child.Pieces,
                    Inline = child.IsDirectory ? null : child.Inline,
                    // an embedded file's data is in its record
                    LostAt = child.IsDirectory ? [] : child.Inline is { Length: > 0 } ? [child.Lba] : child.LostAt,
                    HasLostData = !child.IsDirectory && child.Lost,
                };
                dir.Children.Add(e);
                if (e.IsDirectory) stack.Push((e, child, depth + 1));
            }
            IsoFileSystem.SortChildren(dir);
        }
    }

    private static IEnumerable<(string Name, bool IsDir, Ad Icb)> Names(byte[] d, bool damaged)
    {
        for (int pos = 0; pos + 38 <= d.Length;)
        {
            int nameLen = d[pos + 19], extra = U16(d, pos + 36);
            int len = 38 + nameLen + extra + 3 & ~3;
            // After an unreadable block, look for the next intact record (they start at multiples of 4).
            if (Tag(d, pos, checkCrc: damaged) != 257 || pos + 38 + extra + nameLen > d.Length) { pos += 4; continue; }
            int flags = d[pos + 18];
            var icb = ReadAd(d, pos + 20);
            string name = Characters(d.AsSpan(pos + 38 + extra, nameLen));
            if ((flags & 0x0C) == 0 && icb.Bytes > 0) yield return (name, (flags & 2) != 0, icb); // not deleted, not ".."
            pos += len;
        }
    }

    // ---------------------------------------------------------------- text and dates

    private static string Characters(ReadOnlySpan<byte> b) => b.Length < 2 ? "" : b[0] switch
    {
        8 or 254 => Encoding.Latin1.GetString(b[1..]),
        16 or 255 => Encoding.BigEndianUnicode.GetString(b[1..(b.Length - (b.Length - 1) % 2)]),
        _ => "",
    };

    /// <summary>Fixed-size text field; the last byte says how much of it is used.</summary>
    private static string DString(ReadOnlySpan<byte> b) => Characters(b[..Math.Min(b[^1], b.Length - 1)]).Trim('\0', ' ');

    private static DateTime? Date(byte[] b, int o)
    {
        try
        {
            int tz = U16(b, o), minutes = (tz & 0xFFF) << 20 >> 20; // 12 bit signed
            var t = new DateTime(BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o + 2)), b[o + 4], b[o + 5], b[o + 6], b[o + 7], b[o + 8]);
            if (t.Year < 1970) return null;
            return tz >> 12 == 1 && Math.Abs(minutes) <= 14 * 60 ? new DateTimeOffset(t, TimeSpan.FromMinutes(minutes)).LocalDateTime : t;
        }
        catch (ArgumentException) { return null; }
    }
}
