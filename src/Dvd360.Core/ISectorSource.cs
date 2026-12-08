namespace Dvd360.Core;

/// <summary>Something sectors can be read from: a rescued image file or the disc itself.</summary>
public interface ISectorSource
{
    DiscInfo Info { get; }
    long SectorCount { get; }
    bool IsRawCd { get; }
    /// <summary>False when the source has no cheap way to know (live disc): damage is then not counted up front.</summary>
    bool KnowsDamage { get; }
    bool IsGood(long lba);
    ReadOnlySpan<byte> ReadRaw(long lba);
    (int Length, SectorKind Kind, bool Good) ReadUserData(long lba, Span<byte> dest, SectorKind expected = SectorKind.Unknown);
}

/// <summary>
/// Reads straight from the drive (through <see cref="ISectorDevice"/>, so with timeouts), used to show a disc's
/// contents the moment it is inserted. Results are cached; not thread-safe.
/// </summary>
public sealed class LiveDiscSource(ISectorDevice device) : ISectorSource
{
    private readonly Dictionary<long, byte[]?> _cache = new();
    private readonly byte[] _empty = new byte[CdSector.RawSize];

    public DiscInfo Info => device.Info;
    public long SectorCount => device.Info.TotalSectors;
    public bool IsRawCd => device.Info.IsCd;
    public bool KnowsDamage => false;

    private readonly object _gate = new();

    private byte[]? Get(long lba)
    {
        if (lba < 0 || lba >= SectorCount) return null;
        lock (_gate) return GetLocked(lba);
    }

    private byte[]? GetLocked(long lba)
    {
        if (_cache.TryGetValue(lba, out var hit)) return hit;
        var buf = new byte[device.Info.SectorSize];
        byte[]? result = null;
        // Browsing must stay snappy: one quick try. Getting hard sectors back is the rescue's job.
        uint timeout = device.ReadTimeoutSeconds;
        device.ReadTimeoutSeconds = 3;
        try
        {
            if (device.Read(lba, 1, buf) == ReadOutcome.Ok && (!IsRawCd || CdSector.Verify(buf, lba))) result = buf;
        }
        finally { device.ReadTimeoutSeconds = timeout; }
        if (_cache.Count > 20000) _cache.Clear();
        _cache[lba] = result;
        return result;
    }

    public bool IsGood(long lba) => Get(lba) != null;

    public ReadOnlySpan<byte> ReadRaw(long lba) => Get(lba) ?? _empty.AsSpan(0, device.Info.SectorSize);

    public (int Length, SectorKind Kind, bool Good) ReadUserData(long lba, Span<byte> dest, SectorKind expected = SectorKind.Unknown)
    {
        var raw = Get(lba);
        return SectorData.Extract(raw, IsRawCd, dest, expected);
    }
}

internal static class SectorData
{
    public static (int Length, SectorKind Kind, bool Good) Extract(ReadOnlySpan<byte> raw, bool isRawCd, Span<byte> dest, SectorKind expected)
    {
        bool good = !raw.IsEmpty;
        if (!isRawCd)
        {
            if (good) raw[..2048].CopyTo(dest); else dest[..2048].Clear();
            return (2048, SectorKind.Iso2048, good);
        }
        var kind = good ? CdSector.GetKind(raw) : expected;
        if (kind is SectorKind.Unknown or SectorKind.Audio) kind = expected == SectorKind.Unknown ? SectorKind.Mode1 : expected;
        var (offset, length) = CdSector.UserData(kind);
        if (good) raw.Slice(offset, length).CopyTo(dest);
        else dest[..length].Clear();
        return (length, kind, good);
    }
}
