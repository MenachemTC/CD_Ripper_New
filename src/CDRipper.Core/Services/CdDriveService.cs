using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using CDRipper.Models;

namespace CDRipper.Services;

public sealed record RipOptions(int ReadOffsetSamples, bool SecureMode, bool UseC2 = false);

public sealed class RipStats
{
    public Dictionary<int, int> SuspectSectorsByTrack { get; } = [];
    public int RereadBlocks { get; set; }
    public int TotalSuspectSectors => SuspectSectorsByTrack.Values.Sum();

    /// <summary>Sectors per track that the drive could not read (a scratch). They are replaced with silence.</summary>
    public Dictionary<int, int> UnreadableSectorsByTrack { get; } = [];
    public int TotalUnreadableSectors => UnreadableSectorsByTrack.Values.Sum();

    /// <summary>null = not tried, true = drive returned C2 data, false = drive or Windows refused C2 reads.</summary>
    public bool? C2Available { get; set; }
    public int C2ErrorBlocks { get; set; }

    /// <summary>Failed reads in a row with no success in between, across tracks. Used to stop when the drive stops responding.</summary>
    internal int ConsecutiveFailedReads { get; set; }
}

public sealed record RipOutput(IReadOnlyList<string> Files, RipStats Stats);

/// <summary>Reads the table of contents and raw CD-DA audio directly from an optical drive.</summary>
public sealed class CdDriveService
{
    private const uint IoctlCdromReadToc = 0x00024000;
    private const uint IoctlCdromRawRead = 0x0002403E;
    private const uint IoctlStorageCheckVerify2 = 0x002D0800;
    private const uint IoctlStorageEjectMedia = 0x002D4808;
    private const uint IoctlStorageLoadMedia = 0x002D480C;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlScsiPassThroughDirect = 0x0004D014;

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, FileReadAttributes = 0x80;
    private const uint ShareRead = 1, ShareWrite = 2, OpenExisting = 3;

    private const int RawSectorSize = 2352, CookedSectorSize = 2048, CddaTrackMode = 2;
    private const int C2BytesPerSector = 294;
    private const int DataTrackControlBit = 0x04;
    /// <summary>Gap between the audio session and the data session on an Enhanced CD (lead-out + lead-in + pregap).</summary>
    private const int EnhancedCdSessionGap = 11400;
    private const int SectorsPerRead = 20;
    private const int CacheBustSectors = 20;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    public IReadOnlyList<string> GetDrives() => DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.CDRom).Select(x => x.Name[..2].ToUpperInvariant()).Order().ToArray();

    // ---- Table of contents ------------------------------------------------

    public DiscInfo ReadDisc(string drive)
    {
        using var handle = Open(drive);
        var toc = new byte[804];
        if (!DeviceIoControl(handle, IoctlCdromReadToc, null, 0, toc, toc.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the CD table of contents. Insert an audio CD and close other disc software.");
        var disc = ParseToc(toc, returned, Normalize(drive));
        disc.DriveModel = TryGetDriveModel(handle);
        return disc;
    }

    /// <summary>Parses a CDROM_TOC structure. Separate from ReadDisc so it can be tested without a drive.</summary>
    internal static DiscInfo ParseToc(byte[] toc, int returned, string driveLetter)
    {
        if (returned < 20) throw new InvalidDataException("The drive returned an incomplete CD table of contents.");
        var first = toc[2];
        var last = toc[3];
        if (last < first) throw new InvalidDataException("This disc has no tracks.");

        var entries = new List<(int Number, int Control, int Lba)>();
        var count = Math.Min(last - first + 2, (returned - 4) / 8);
        for (var i = 0; i < count; i++)
        {
            var o = 4 + i * 8;
            var control = toc[o + 1] & 0x0F;
            var number = toc[o + 2];
            var lba = ((toc[o + 5] * 60 + toc[o + 6]) * 75 + toc[o + 7]) - 150;
            entries.Add((number, control, lba));
        }

        var leadOut = entries.FirstOrDefault(x => x.Number == 0xAA).Lba;
        if (leadOut <= 0 && entries.Count > last - first + 1) leadOut = entries[^1].Lba;

        var trackEntries = entries.Where(x => x.Number >= first && x.Number <= last).OrderBy(x => x.Number).ToList();
        if (trackEntries.Count != last - first + 1) throw new InvalidDataException("The drive returned an incomplete CD table of contents.");

        static bool IsData((int Number, int Control, int Lba) e) => (e.Control & DataTrackControlBit) != 0;
        if (trackEntries.All(IsData)) throw new InvalidDataException("This is a data disc, not an audio CD.");
        if (IsData(trackEntries[0])) throw new NotSupportedException("Mixed-mode discs (data track first) are not supported yet.");

        var audioEntries = trackEntries.TakeWhile(e => !IsData(e)).ToList();
        if (trackEntries.Skip(audioEntries.Count).Any(e => !IsData(e)))
            throw new NotSupportedException("This disc has audio tracks after a data track, which is not supported yet.");
        var audioLeadOut = audioEntries.Count < trackEntries.Count ? trackEntries[audioEntries.Count].Lba - EnhancedCdSessionGap : leadOut;

        var tracks = new List<DiscTrack>();
        for (var i = 0; i < audioEntries.Count; i++)
        {
            var start = audioEntries[i].Lba;
            var end = i == audioEntries.Count - 1 ? audioLeadOut : audioEntries[i + 1].Lba;
            if (end <= start) throw new InvalidDataException($"Invalid track boundary for track {audioEntries[i].Number}.");
            tracks.Add(new DiscTrack { Number = audioEntries[i].Number, StartLba = start, EndLba = end });
        }

        var audioFirst = (byte)audioEntries[0].Number;
        var audioLast = (byte)audioEntries[^1].Number;
        return new DiscInfo
        {
            DriveLetter = driveLetter,
            FirstTrack = audioFirst,
            LastTrack = audioLast,
            LeadOutLba = audioLeadOut,
            Tracks = tracks,
            MusicBrainzDiscId = DiscIdService.Calculate(audioFirst, audioLast, audioLeadOut, tracks),
        };
    }

    // ---- Drive control ----------------------------------------------------

    /// <summary>Vendor and product as reported by the drive, e.g. "HL-DT-ST BD-RE WH16NS60".</summary>
    public string GetDriveModel(string drive)
    {
        try
        {
            using var handle = CreateFile($@"\\.\{Normalize(drive)}", 0, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            return handle.IsInvalid ? "" : TryGetDriveModel(handle);
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static string TryGetDriveModel(SafeFileHandle handle)
    {
        // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0) }
        var query = new byte[12];
        var output = new byte[1024];
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out var returned, IntPtr.Zero) || returned < 28)
            return "";
        return ParseDeviceDescriptor(output, returned);
    }

    /// <summary>Reads vendor and product strings from a STORAGE_DEVICE_DESCRIPTOR.</summary>
    internal static string ParseDeviceDescriptor(byte[] descriptor, int length)
    {
        string Read(int offsetField)
        {
            var offset = BitConverter.ToInt32(descriptor, offsetField);
            if (offset <= 0 || offset >= length) return "";
            var end = offset;
            while (end < length && descriptor[end] != 0) end++;
            return Encoding.ASCII.GetString(descriptor, offset, end - offset).Trim();
        }
        var vendor = Read(12);
        var product = Read(16);
        return string.Join(' ', new[] { vendor, product }.Where(s => s.Length > 0));
    }

    /// <summary>Opens the tray. Returns false if the drive refused (for example, a slot-loading drive in use).</summary>
    public bool Eject(string drive)
    {
        try
        {
            using var handle = Open(drive);
            return DeviceIoControl(handle, IoctlStorageEjectMedia, null, 0, null, 0, out _, IntPtr.Zero);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Closes the tray where supported. Not an error if the drive cannot do it.</summary>
    public void CloseTray(string drive)
    {
        try
        {
            using var handle = Open(drive);
            DeviceIoControl(handle, IoctlStorageLoadMedia, null, 0, null, 0, out _, IntPtr.Zero);
        }
        catch (Exception)
        {
            // Many drives (laptops, slot loaders) cannot close the tray themselves.
        }
    }

    public bool IsDiscPresent(string drive)
    {
        try
        {
            using var handle = CreateFile($@"\\.\{Normalize(drive)}", FileReadAttributes, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            return !handle.IsInvalid && DeviceIoControl(handle, IoctlStorageCheckVerify2, null, 0, null, 0, out _, IntPtr.Zero);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Waits until the current disc is removed (if any) and a new disc is ready to read.</summary>
    public async Task WaitForNewDiscAsync(string drive, CancellationToken ct)
    {
        while (IsDiscPresent(drive)) await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
        while (!IsDiscPresent(drive)) await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
        // Give the drive time to spin up and read the TOC.
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
    }

    // ---- Ripping ------------------------------------------------------------

    public async Task<RipOutput> RipToWaveAsync(DiscInfo disc, string folder, RipOptions options, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        return await Task.Run(() =>
        {
            var files = new List<string>();
            var stats = new RipStats();
            using var handle = Open(disc.DriveLetter, preferWrite: options.UseC2);
            var source = new DriveSectorSource(handle, disc.LeadOutLba);
            var index = 0;
            foreach (var track in disc.Tracks)
            {
                ct.ThrowIfCancellationRequested();
                index++;
                var path = Path.Combine(folder, $"{track.Number:00}.wav");
                TrackRipper.RipTrack(source, disc.LeadOutLba, track, options, stats, path, index, disc.Tracks.Count, progress, ct);
                files.Add(path);
            }
            return new RipOutput(files, stats);
        }, ct);
    }

    /// <summary>
    /// Rips hidden track one audio (the extra pregap before track 1) to a WAV file.
    /// Returns null when the disc has none, the drive cannot read the pregap, or it is silent.
    /// </summary>
    public async Task<string?> RipHiddenTrackAsync(DiscInfo disc, string folder, RipOptions options, RipStats stats, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        if (!disc.HasHiddenTrack) return null;
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "00.wav");
        try
        {
            await Task.Run(() =>
            {
                using var handle = Open(disc.DriveLetter, preferWrite: options.UseC2);
                var hidden = new DiscTrack { Number = 0, StartLba = 0, EndLba = disc.HiddenTrackSectors };
                TrackRipper.RipTrack(new DriveSectorSource(handle, disc.LeadOutLba), disc.LeadOutLba, hidden, options, stats, path, 0, disc.Tracks.Count, progress, ct);
            }, ct);
        }
        catch (Exception ex) when (ex is Win32Exception or DriveStoppedException)
        {
            // Many drives cannot read the pregap of track 1.
            ForgetHiddenTrack(stats, path);
            return null;
        }
        if (WaveFile.IsSilent(path))
        {
            ForgetHiddenTrack(stats, path);
            return null;
        }
        return path;
    }

    private static void ForgetHiddenTrack(RipStats stats, string path)
    {
        TryDelete(path);
        stats.UnreadableSectorsByTrack.Remove(0);
        stats.SuspectSectorsByTrack.Remove(0);
        stats.ConsecutiveFailedReads = 0;
    }

    /// <summary>Reads a raw sector range (no offset correction). Used by drive offset detection.</summary>
    public byte[] ReadRawRange(string drive, int startLba, int sectors, int leadOut, CancellationToken ct)
    {
        using var handle = Open(drive);
        var result = new byte[sectors * RawSectorSize];
        var done = 0;
        while (done < sectors)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(SectorsPerRead, sectors - done);
            var data = ReadClamped(handle, startLba + done, count, leadOut);
            Buffer.BlockCopy(data, 0, result, done * RawSectorSize, data.Length);
            done += count;
        }
        return result;
    }

    /// <summary>Reads a sector range; sectors outside the audio area are returned as silence.</summary>
    private static byte[] ReadClamped(SafeFileHandle handle, int lba, int sectors, int leadOut)
    {
        var result = new byte[sectors * RawSectorSize];
        var first = Math.Max(lba, 0);
        var end = Math.Min(lba + sectors, leadOut);
        if (end <= first) return result;
        var data = ReadSectors(handle, first, end - first);
        Buffer.BlockCopy(data, 0, result, (first - lba) * RawSectorSize, data.Length);
        return result;
    }

    /// <summary>Connects the track reader to a real drive.</summary>
    private sealed class DriveSectorSource : ISectorSource
    {
        private readonly SafeFileHandle _handle;
        private readonly int _leadOut;

        public DriveSectorSource(SafeFileHandle handle, int leadOut)
        {
            _handle = handle;
            _leadOut = leadOut;
        }

        public byte[] Read(int lba, int sectors) => CdDriveService.ReadSectors(_handle, lba, sectors);

        public byte[] ReadQuick(int lba) => CdDriveService.ReadSectors(_handle, lba, 1, attempts: 2, pauseBetween: false);

        public byte[]? ReadWithC2(int lba, int sectors, out int errorSectors) => CdDriveService.TryReadSectorsWithC2(_handle, lba, sectors, out errorSectors);

        public void BustCache(int lba) => CdDriveService.BustCache(_handle, lba, _leadOut);
    }

    /// <summary>Best effort: read a distant area so the next read comes from the disc rather than the drive's cache.</summary>
    private static void BustCache(SafeFileHandle handle, int lba, int leadOut)
    {
        var far = lba > leadOut / 2 ? 0 : Math.Max(0, leadOut - CacheBustSectors);
        var length = Math.Min(CacheBustSectors, leadOut - far);
        if (length <= 0) return;
        try { ReadSectors(handle, far, length); }
        catch (Win32Exception) { }
    }

    private static byte[] ReadSectors(SafeFileHandle handle, int lba, int sectors, int attempts = 2, bool pauseBetween = true)
    {
        var input = new byte[16];
        BitConverter.GetBytes((long)lba * CookedSectorSize).CopyTo(input, 0);
        BitConverter.GetBytes(sectors).CopyTo(input, 8);
        BitConverter.GetBytes(CddaTrackMode).CopyTo(input, 12);
        var data = new byte[sectors * RawSectorSize];
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (DeviceIoControl(handle, IoctlCdromRawRead, input, input.Length, data, data.Length, out var returned, IntPtr.Zero) && returned == data.Length) return data;
            if (pauseBetween && attempt < attempts) Thread.Sleep(100 * attempt);
        }
        throw new Win32Exception(Marshal.GetLastWin32Error(), $"The drive could not read audio sectors at LBA {lba}. Clean the disc and retry.");
    }

    /// <summary>
    /// READ CD (0xBE) through SCSI pass-through, requesting audio plus C2 error pointers.
    /// Returns the audio, or null if the drive or Windows does not allow it (needs a read/write handle).
    /// </summary>
    private static byte[]? TryReadSectorsWithC2(SafeFileHandle handle, int lba, int sectors, out int errorSectors)
    {
        errorSectors = 0;
        if (IntPtr.Size != 8) return null; // The structure layout below is for 64-bit Windows.

        var perSector = RawSectorSize + C2BytesPerSector;
        var buffer = new byte[sectors * perSector];
        var request = BuildReadCdWithC2Request(lba, sectors, buffer.Length);
        var dataHandle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        var requestHandle = GCHandle.Alloc(request, GCHandleType.Pinned);
        try
        {
            BitConverter.TryWriteBytes(request.AsSpan(24, 8), dataHandle.AddrOfPinnedObject().ToInt64());
            var pointer = requestHandle.AddrOfPinnedObject();
            if (!DeviceIoControl(handle, IoctlScsiPassThroughDirect, pointer, request.Length, pointer, request.Length, out _, IntPtr.Zero)) return null;
            if (request[2] != 0) return null; // SCSI status not GOOD (e.g. command not supported)
        }
        finally
        {
            requestHandle.Free();
            dataHandle.Free();
        }

        var audio = new byte[sectors * RawSectorSize];
        for (var s = 0; s < sectors; s++)
        {
            Buffer.BlockCopy(buffer, s * perSector, audio, s * RawSectorSize, RawSectorSize);
            var c2 = buffer.AsSpan(s * perSector + RawSectorSize, C2BytesPerSector);
            if (c2.IndexOfAnyExcept((byte)0) >= 0) errorSectors++;
        }
        return audio;
    }

    /// <summary>SCSI_PASS_THROUGH_DIRECT (64-bit layout, 56 bytes) followed by a 4-byte filler and 32 bytes of sense data.</summary>
    internal static byte[] BuildReadCdWithC2Request(int lba, int sectors, int transferLength)
    {
        const int structSize = 56;
        var request = new byte[structSize + 4 + 32];
        BitConverter.TryWriteBytes(request.AsSpan(0, 2), (ushort)structSize); // Length
        request[6] = 12;                                                      // CdbLength
        request[7] = 32;                                                      // SenseInfoLength
        request[8] = 1;                                                       // DataIn = SCSI_IOCTL_DATA_IN
        BitConverter.TryWriteBytes(request.AsSpan(12, 4), (uint)transferLength);
        BitConverter.TryWriteBytes(request.AsSpan(16, 4), 30u);              // TimeOutValue (seconds)
        BitConverter.TryWriteBytes(request.AsSpan(32, 4), (uint)(structSize + 4)); // SenseInfoOffset
        var cdb = request.AsSpan(36, 16);
        cdb[0] = 0xBE;                           // READ CD
        cdb[1] = 0x04;                           // Expected sector type: CD-DA
        cdb[2] = (byte)(lba >> 24); cdb[3] = (byte)(lba >> 16); cdb[4] = (byte)(lba >> 8); cdb[5] = (byte)lba;
        cdb[6] = (byte)(sectors >> 16); cdb[7] = (byte)(sectors >> 8); cdb[8] = (byte)sectors;
        cdb[9] = 0x12;                           // User data + C2 error bits (294 bytes per sector)
        return request;
    }

    private static SafeFileHandle Open(string drive, bool preferWrite = false)
    {
        var normalized = Normalize(drive);
        var path = $@"\\.\{normalized}";
        if (preferWrite)
        {
            // SCSI pass-through (C2) needs read/write access; fall back to read-only if Windows refuses.
            var rw = CreateFile(path, GenericRead | GenericWrite, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (!rw.IsInvalid) return rw;
            rw.Dispose();
        }
        var h = CreateFile(path, GenericRead, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not open CD drive {normalized}.");
        return h;
    }

    private static string Normalize(string drive)
    {
        var d = drive.Trim().TrimEnd('\\');
        if (d.Length < 2 || d[1] != ':') throw new ArgumentException("Choose a valid CD drive.", nameof(drive));
        return d[..2].ToUpperInvariant();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}

public static class WaveFile
{
    public const int HeaderBytes = 44;

    public static void WriteHeader(Stream s, int dataLength)
    {
        using var w = new BinaryWriter(s, Encoding.ASCII, true);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataLength);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(44100);
        w.Write(44100 * 2 * 16 / 8);
        w.Write((short)(2 * 16 / 8));
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataLength);
    }

    /// <summary>True if every sample is within ±threshold (default: digital near-silence).</summary>
    public static bool IsSilent(string path, short threshold = 16)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        stream.Seek(HeaderBytes, SeekOrigin.Begin);
        var buffer = new byte[1 << 16];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i + 1 < read; i += 2)
            {
                var sample = BitConverter.ToInt16(buffer, i);
                if (sample > threshold || sample < -threshold) return false;
            }
        }
        return true;
    }
}
