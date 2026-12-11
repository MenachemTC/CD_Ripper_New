using System.ComponentModel;
using CDRipper.Services;

/// <summary>
/// A pretend disc for ripping tests. Every sector holds predictable, non-zero bytes. Chosen sectors can be made
/// unreadable (a scratch), the whole disc can be made unreadable (a dead drive), and single reads can be
/// corrupted (a flaky read).
/// </summary>
internal sealed class FakeDisc : ISectorSource
{
    public const int SectorSize = 2352;

    public HashSet<int> BadSectors { get; } = [];
    public bool AllBad { get; set; }

    /// <summary>Called as (start sector, how many times a read has started there, data) and may return changed data.</summary>
    public Func<int, int, byte[], byte[]>? Tamper { get; set; }

    public int BustCalls { get; private set; }
    public int SectorsRead { get; private set; }
    private readonly Dictionary<int, int> _readsByStart = [];

    /// <summary>The byte at a position inside a sector. Never all zero over a whole sector.</summary>
    public static byte ByteAt(int sector, int index) => (byte)(((sector * 131) + (index * 7) + 1) & 0xFF);

    public byte[] Read(int lba, int sectors)
    {
        var number = _readsByStart.GetValueOrDefault(lba) + 1;
        _readsByStart[lba] = number;
        var data = new byte[sectors * SectorSize];
        for (var s = 0; s < sectors; s++)
        {
            if (AllBad || BadSectors.Contains(lba + s))
                throw new Win32Exception(23, "Data error (cyclic redundancy check)");
            for (var i = 0; i < SectorSize; i++) data[s * SectorSize + i] = ByteAt(lba + s, i);
        }
        SectorsRead += sectors;
        return Tamper is null ? data : Tamper(lba, number, data);
    }

    public byte[] ReadQuick(int lba) => Read(lba, 1);

    public byte[]? ReadWithC2(int lba, int sectors, out int errorSectors)
    {
        errorSectors = 0;
        return null;
    }

    public void BustCache(int lba) => BustCalls++;
}
