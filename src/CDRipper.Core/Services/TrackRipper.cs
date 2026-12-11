using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using CDRipper.Models;

namespace CDRipper.Services;

/// <summary>Where audio sectors come from. The real drive implements this; the self-tests use a pretend disc.</summary>
internal interface ISectorSource
{
    /// <summary>Reads whole sectors. Throws Win32Exception when the drive cannot read them.</summary>
    byte[] Read(int lba, int sectors);

    /// <summary>Reads one sector without long waits, for damaged areas. Throws Win32Exception on failure.</summary>
    byte[] ReadQuick(int lba);

    /// <summary>Reads audio plus C2 error pointers, or returns null when the drive or Windows does not allow it.</summary>
    byte[]? ReadWithC2(int lba, int sectors, out int errorSectors);

    /// <summary>Best effort: makes the next read come from the disc and not from the drive's cache.</summary>
    void BustCache(int lba);
}

/// <summary>Raised when the drive keeps failing and nothing at all can be read any more.</summary>
internal sealed class DriveStoppedException : IOException
{
    public DriveStoppedException(string message) : base(message) { }
}

/// <summary>
/// Reads one track into a WAV file.
///
/// Scratches: a sector the drive cannot read never stops the rip. It is replaced with silence (like a CD player
/// skipping over a scratch), the rip carries on, and the number of lost sectors is recorded so the track name can
/// say how much was recovered. After a few failures in a row the reader skips ahead, so a deep scratch does not
/// cost minutes of waiting. The rip only stops when the drive has stopped returning anything at all.
///
/// Speed: secure mode used to jump across the disc to flush the drive's cache for every 20 sectors. Now the whole
/// track is read once, then read a second time in order, and the two are compared; only blocks that disagree are
/// re-read. The cache is flushed once per track instead of once per block.
/// </summary>
internal static class TrackRipper
{
    public const int RawSectorSize = 2352;
    public const int BytesPerSample = 4;
    public const int SectorsPerRead = 20;

    /// <summary>Extra reads when the two passes disagree about a block.</summary>
    public const int MaxSecureRereads = 5;

    private const int MaxVerifyFailures = 5;
    private const int ProbeFailuresBeforeSkip = 3;
    private const int FirstSkipSectors = 4;
    private const int MaxSkipSectors = 6000;
    private const int CarefulUntilGoodRun = 60;
    private const int GiveUpAfterFailedReads = 60;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private sealed record Block(int Lba, int Sectors, int Within, int Take, long FileOffset, byte[] Hash);

    public static void RipTrack(ISectorSource source, int leadOutLba, DiscTrack track, RipOptions options, RipStats stats, string path, int index, int count, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        var totalBytes = (long)track.SectorCount * RawSectorSize;
        var secure = options.SecureMode;
        var name = track.Number == 0 ? "hidden track" : $"track {track.Number:00}";
        var label = secure ? "Securely reading" : "Reading";
        var firstPassShare = secure ? 50d : 100d;
        var salvage = new Salvager(source, stats, track.Number);
        var blocks = new List<Block>();

        void Report(string text, double percent) => progress?.Report(new RipProgress(Math.Max(index, 1), count, percent, text));

        using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        WaveFile.WriteHeader(output, checked((int)totalBytes));

        // Offset correction: shift the read window by the drive's read offset (in samples).
        var cursor = (long)track.StartLba * RawSectorSize + (long)options.ReadOffsetSamples * BytesPerSample;
        var remaining = totalBytes;
        var clock = Stopwatch.StartNew();
        Report($"{label} {name}", 0);
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var lba = (int)Math.Floor(cursor / (double)RawSectorSize);
            var within = (int)(cursor - (long)lba * RawSectorSize);
            var sectors = (int)Math.Min(SectorsPerRead, (within + remaining + RawSectorSize - 1) / RawSectorSize);
            var data = ReadFirstPass(salvage, lba, sectors, leadOutLba, options.UseC2 && secure, out var verified, out var unreadable);
            var take = (int)Math.Min(remaining, data.Length - within);
            var fileOffset = WaveFile.HeaderBytes + (totalBytes - remaining);
            output.Write(data, within, take);
            if (secure && !verified && unreadable == 0)
                blocks.Add(new Block(lba, sectors, within, take, fileOffset, SHA256.HashData(data.AsSpan(within, take))));
            cursor += take;
            remaining -= take;
            if (clock.Elapsed >= ProgressInterval || remaining == 0)
            {
                var damaged = stats.UnreadableSectorsByTrack.GetValueOrDefault(track.Number) > 0 ? " (skipping damaged spots)" : "";
                Report($"{label} {name}{damaged}", (totalBytes - remaining) * firstPassShare / totalBytes);
                clock.Restart();
            }
        }

        if (secure && blocks.Count > 0)
            VerifySecondPass(source, output, blocks, leadOutLba, stats, track.Number, name, Report, ct);
        output.Flush(true);
    }

    /// <summary>The percentage of a track that was recovered. Rounds down and never says 100 for a damaged track.</summary>
    public static int RecoveredPercent(int unreadableSectors, int totalSectors)
    {
        if (totalSectors <= 0 || unreadableSectors <= 0) return 100;
        var good = totalSectors - Math.Min(unreadableSectors, totalSectors);
        return Math.Clamp((int)Math.Floor(100d * good / totalSectors), 0, 99);
    }

    private static byte[] ReadFirstPass(Salvager salvage, int lba, int sectors, int leadOut, bool tryC2, out bool verified, out int unreadable)
    {
        var result = new byte[sectors * RawSectorSize];
        verified = true; // Sectors outside the audio area are silence and need no checking.
        unreadable = 0;
        var first = Math.Max(lba, 0);
        var end = Math.Min(lba + sectors, leadOut);
        if (end <= first) return result;
        var data = salvage.Read(first, end - first, tryC2, out verified, out unreadable);
        Buffer.BlockCopy(data, 0, result, (first - lba) * RawSectorSize, data.Length);
        return result;
    }

    private static byte[] ReadWhole(ISectorSource source, Block block, int leadOutLba)
    {
        var data = new byte[block.Sectors * RawSectorSize];
        var first = Math.Max(block.Lba, 0);
        var end = Math.Min(block.Lba + block.Sectors, leadOutLba);
        if (end <= first) return data;
        var read = source.Read(first, end - first);
        Buffer.BlockCopy(read, 0, data, (first - block.Lba) * RawSectorSize, read.Length);
        return data;
    }

    private static void MarkSuspect(RipStats stats, int track, int sectors) =>
        stats.SuspectSectorsByTrack[track] = stats.SuspectSectorsByTrack.GetValueOrDefault(track) + sectors;

    private static void VerifySecondPass(ISectorSource source, FileStream output, IReadOnlyList<Block> blocks, int leadOutLba, RipStats stats, int trackNumber, string name, Action<string, double> report, CancellationToken ct)
    {
        // The second pass reads in order from the start, so the drive's cache cannot hold what it asks for.
        // One flush for the whole track is enough.
        source.BustCache(blocks[0].Lba);
        var failures = 0;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < blocks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var block = blocks[i];
            byte[]? second = null;
            if (failures < MaxVerifyFailures)
            {
                try { second = ReadWhole(source, block, leadOutLba); }
                catch (Win32Exception) { failures++; }
            }

            if (second is null)
            {
                MarkSuspect(stats, trackNumber, block.Sectors); // Could not be checked a second time.
            }
            else if (!SHA256.HashData(second.AsSpan(block.Within, block.Take)).AsSpan().SequenceEqual(block.Hash))
            {
                var first = new byte[block.Take];
                output.Position = block.FileOffset;
                output.ReadExactly(first);
                var best = Resolve(source, block, first, second.AsSpan(block.Within, block.Take).ToArray(), leadOutLba, stats, trackNumber);
                if (!best.AsSpan().SequenceEqual(first))
                {
                    output.Position = block.FileOffset;
                    output.Write(best, 0, best.Length);
                }
            }

            if (clock.Elapsed >= ProgressInterval || i == blocks.Count - 1)
            {
                report($"Verifying {name}", 50 + (i + 1) * 50d / blocks.Count);
                clock.Restart();
            }
        }
    }

    /// <summary>The two passes disagreed: read the block again until two reads agree (majority wins).</summary>
    private static byte[] Resolve(ISectorSource source, Block block, byte[] first, byte[] second, int leadOutLba, RipStats stats, int trackNumber)
    {
        stats.RereadBlocks++;
        var seen = new Dictionary<string, (byte[] Data, int Count)>();
        void Record(byte[] data)
        {
            var key = Convert.ToBase64String(SHA256.HashData(data));
            seen[key] = seen.TryGetValue(key, out var existing) ? (existing.Data, existing.Count + 1) : (data, 1);
        }
        Record(first);
        Record(second);
        for (var attempt = 0; attempt < MaxSecureRereads; attempt++)
        {
            source.BustCache(block.Lba);
            byte[] again;
            try { again = ReadWhole(source, block, leadOutLba); }
            catch (Win32Exception) { break; }
            Record(again.AsSpan(block.Within, block.Take).ToArray());
            var best = seen.Values.MaxBy(v => v.Count);
            if (best.Count >= 2) return best.Data;
        }
        MarkSuspect(stats, trackNumber, block.Sectors);
        return seen.Values.MaxBy(v => v.Count).Data;
    }

    /// <summary>Reads blocks of sectors. If a block cannot be read it goes sector by sector and fills what it cannot read with silence.</summary>
    private sealed class Salvager
    {
        private readonly ISectorSource _source;
        private readonly RipStats _stats;
        private readonly int _track;
        private bool _careful;
        private int _goodRun, _failedInARow, _skipRemaining, _escalation;

        public Salvager(ISectorSource source, RipStats stats, int track)
        {
            _source = source;
            _stats = stats;
            _track = track;
        }

        public byte[] Read(int lba, int sectors, bool tryC2, out bool verified, out int unreadable)
        {
            verified = false;
            unreadable = 0;
            if (!_careful && _skipRemaining == 0)
            {
                try
                {
                    if (tryC2 && _stats.C2Available != false)
                    {
                        var withC2 = _source.ReadWithC2(lba, sectors, out var c2Errors);
                        if (withC2 is null)
                        {
                            _stats.C2Available = false;
                        }
                        else
                        {
                            _stats.C2Available = true;
                            if (c2Errors == 0)
                            {
                                verified = true; // The drive says this block is clean; no second pass needed.
                                ReadSucceeded();
                                return withC2;
                            }
                            _stats.C2ErrorBlocks++;
                        }
                    }
                    var data = _source.Read(lba, sectors);
                    ReadSucceeded();
                    return data;
                }
                catch (Win32Exception)
                {
                    CountFailure();
                    _careful = true;
                    _goodRun = 0;
                }
            }
            return ReadCarefully(lba, sectors, out unreadable);
        }

        private byte[] ReadCarefully(int lba, int sectors, out int unreadable)
        {
            var result = new byte[sectors * RawSectorSize];
            unreadable = 0;
            for (var i = 0; i < sectors; i++)
            {
                if (_skipRemaining > 0)
                {
                    _skipRemaining--;
                    unreadable++;
                    continue;
                }
                try
                {
                    var data = _source.ReadQuick(lba + i);
                    Buffer.BlockCopy(data, 0, result, i * RawSectorSize, RawSectorSize);
                    ReadSucceeded();
                    if (++_goodRun >= CarefulUntilGoodRun) _careful = false;
                }
                catch (Win32Exception)
                {
                    unreadable++;
                    _goodRun = 0;
                    _careful = true;
                    CountFailure();
                    if (++_failedInARow >= ProbeFailuresBeforeSkip)
                    {
                        // Jump past the damage, a little further each time it continues.
                        _skipRemaining = Math.Min(MaxSkipSectors, FirstSkipSectors << Math.Min(_escalation, 12));
                        _escalation++;
                        _failedInARow = 0;
                    }
                }
            }
            if (unreadable > 0)
                _stats.UnreadableSectorsByTrack[_track] = _stats.UnreadableSectorsByTrack.GetValueOrDefault(_track) + unreadable;
            return result;
        }

        private void ReadSucceeded()
        {
            _stats.ConsecutiveFailedReads = 0;
            _failedInARow = 0;
            _escalation = 0;
        }

        private void CountFailure()
        {
            _stats.ConsecutiveFailedReads++;
            if (_stats.ConsecutiveFailedReads >= GiveUpAfterFailedReads)
                throw new DriveStoppedException($"The drive stopped reading this disc (track {_track:00}). Clean the disc, check the drive and try again.");
        }
    }
}
