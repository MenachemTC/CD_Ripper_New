using System.Text;
using CDRipper.Models;

namespace CDRipper.Services;

/// <summary>Writes an EAC-style extraction log and a cue sheet next to the ripped tracks.</summary>
public static class RipLogWriter
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static string WriteLog(string folder, DiscInfo disc, AlbumMetadata album, RipOptions options, RipStats stats, AccurateRipResult? accurateRip, IReadOnlyList<string> outputFiles, string format, string? hiddenTrackFile = null)
    {
        var sb = new StringBuilder();
        var version = typeof(RipLogWriter).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        sb.AppendLine($"CD Ripper {version} extraction log");
        sb.AppendLine($"Date: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine();
        sb.AppendLine($"Artist: {album.Artist}");
        sb.AppendLine($"Album: {album.Album}");
        if (!string.IsNullOrWhiteSpace(album.ReleaseId)) sb.AppendLine($"MusicBrainz release: {album.ReleaseId}");
        sb.AppendLine();
        sb.AppendLine($"Drive: {disc.DriveLetter}{(string.IsNullOrWhiteSpace(disc.DriveModel) ? "" : $" ({disc.DriveModel})")}");
        sb.AppendLine($"Read offset correction: {options.ReadOffsetSamples} samples");
        sb.AppendLine($"Read mode: {(options.SecureMode ? "Secure (every track read twice and compared, re-read on mismatch)" : "Quick (single pass)")}");
        if (options.SecureMode && options.UseC2)
            sb.AppendLine(stats.C2Available switch
            {
                true => $"C2 error pointers: used ({stats.C2ErrorBlocks} blocks flagged and re-read)",
                false => "C2 error pointers: not available on this drive or account; used double reads instead",
                _ => "C2 error pointers: not used",
            });
        sb.AppendLine($"Output format: {format}");
        sb.AppendLine($"MusicBrainz disc ID: {disc.MusicBrainzDiscId}");
        var (id1, id2, cddb) = AccurateRipService.ComputeDiscIds(disc);
        sb.AppendLine($"AccurateRip disc ID: {disc.Tracks.Count:000}-{id1:x8}-{id2:x8}-{cddb:x8}");
        if (disc.HasHiddenTrack)
            sb.AppendLine(hiddenTrackFile is null
                ? $"Hidden track one audio: {disc.HiddenTrackSectors} sectors before track 1 (silent, unreadable or not ripped)"
                : $"Hidden track one audio: ripped as {Path.GetFileName(hiddenTrackFile)} ({TimeSpan.FromSeconds(disc.HiddenTrackSectors / 75d):mm\\:ss})");
        sb.AppendLine();

        for (var i = 0; i < disc.Tracks.Count; i++)
        {
            var track = disc.Tracks[i];
            sb.AppendLine($"Track {track.Number:00}");
            if (i < outputFiles.Count) sb.AppendLine($"  File: {Path.GetFileName(outputFiles[i])}");
            sb.AppendLine($"  Start sector: {track.StartLba}  Length: {track.Duration:mm\\:ss} ({track.SectorCount} sectors)");
            var unreadable = stats.UnreadableSectorsByTrack.GetValueOrDefault(track.Number);
            if (unreadable > 0)
                sb.AppendLine($"  Damaged: {unreadable} of {track.SectorCount} sectors could not be read and were replaced with silence ({RipPipeline.RecoveredPercent(unreadable, track.SectorCount)}% recovered)");
            if (options.SecureMode)
            {
                var suspect = stats.SuspectSectorsByTrack.GetValueOrDefault(track.Number);
                sb.AppendLine(suspect == 0 ? "  Secure read: OK" : $"  Secure read: {suspect} suspect sectors (reads never agreed)");
            }
            var ar = accurateRip?.Tracks.FirstOrDefault(t => t.TrackNumber == track.Number);
            if (ar is not null)
            {
                sb.AppendLine($"  AccurateRip CRC v1 {ar.CrcV1:X8}  v2 {ar.CrcV2:X8}");
                sb.AppendLine(ar.Matched
                    ? $"  AccurateRip: accurately ripped (confidence {ar.Confidence})"
                    : accurateRip!.DiscFound ? "  AccurateRip: NO MATCH" : "  AccurateRip: disc not in database");
            }
            sb.AppendLine();
        }

        if (accurateRip is not null) sb.AppendLine(accurateRip.Message);
        if (options.SecureMode)
            sb.AppendLine(stats.TotalSuspectSectors == 0
                ? $"Secure read: no errors ({stats.RereadBlocks} blocks needed re-reading)."
                : $"Secure read: {stats.TotalSuspectSectors} suspect sectors. These tracks may contain audible errors.");
        if (stats.TotalUnreadableSectors > 0)
            sb.AppendLine($"Unreadable: {stats.TotalUnreadableSectors} sectors could not be read (scratches) and are silent in the output.");
        sb.AppendLine("End of log");

        var path = Path.Combine(folder, "rip.log");
        File.WriteAllText(path, sb.ToString(), Utf8);
        return path;
    }

    /// <summary>
    /// Writes a per-file cue sheet. When a hidden track was ripped it becomes INDEX 00 of track 1,
    /// so players and burners that understand cue sheets put it back in the pregap.
    /// </summary>
    public static string WriteCue(string folder, AlbumMetadata album, IReadOnlyList<string> outputFiles, string? hiddenTrackFile = null)
    {
        static string Quote(string? value) => "\"" + (value ?? "").Replace('"', '\'') + "\"";
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(album.Date)) sb.AppendLine($"REM DATE {album.Date}");
        if (!string.IsNullOrWhiteSpace(album.ReleaseId)) sb.AppendLine($"REM MUSICBRAINZ_ALBUMID {album.ReleaseId}");
        sb.AppendLine($"PERFORMER {Quote(album.Artist)}");
        sb.AppendLine($"TITLE {Quote(album.Album)}");
        for (var i = 0; i < outputFiles.Count; i++)
        {
            var number = i + 1;
            var track = album.Tracks.FirstOrDefault(t => t.Number == number);
            if (number == 1 && hiddenTrackFile is not null)
            {
                sb.AppendLine($"FILE {Quote(Path.GetFileName(hiddenTrackFile))} WAVE");
                sb.AppendLine("  TRACK 01 AUDIO");
                sb.AppendLine($"    TITLE {Quote(track?.Title)}");
                sb.AppendLine($"    PERFORMER {Quote(string.IsNullOrWhiteSpace(track?.Artist) ? album.Artist : track!.Artist)}");
                sb.AppendLine("    INDEX 00 00:00:00");
                sb.AppendLine($"FILE {Quote(Path.GetFileName(outputFiles[i]))} WAVE");
                sb.AppendLine("    INDEX 01 00:00:00");
                continue;
            }
            sb.AppendLine($"FILE {Quote(Path.GetFileName(outputFiles[i]))} WAVE");
            sb.AppendLine($"  TRACK {number:00} AUDIO");
            sb.AppendLine($"    TITLE {Quote(track?.Title)}");
            sb.AppendLine($"    PERFORMER {Quote(string.IsNullOrWhiteSpace(track?.Artist) ? album.Artist : track!.Artist)}");
            sb.AppendLine("    INDEX 01 00:00:00");
        }
        var path = Path.Combine(folder, "album.cue");
        File.WriteAllText(path, sb.ToString(), Utf8);
        return path;
    }
}
