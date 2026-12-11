using System.Text.Json;
using CDRipper.Models;

namespace CDRipper.Services;

public sealed record RipResult(string LocalFolder, string? ExportedTo, IReadOnlyList<string> Files, string? HiddenTrackFile, AccurateRipResult? AccurateRip, RipStats Stats, IReadOnlyDictionary<int, string> TrackVerification, string Summary);

/// <summary>Runs a complete rip: read, verify, encode, log and export.</summary>
public sealed class RipPipeline
{
    private readonly CdDriveService _drive;
    private readonly AccurateRipService _accurateRip;
    private readonly EncoderService _encoder;
    private readonly ExportService _export;

    public RipPipeline(CdDriveService? drive = null, AccurateRipService? accurateRip = null, EncoderService? encoder = null, ExportService? export = null)
    {
        _drive = drive ?? new CdDriveService();
        _accurateRip = accurateRip ?? new AccurateRipService();
        _encoder = encoder ?? new EncoderService();
        _export = export ?? new ExportService();
    }

    public static string? Validate(DiscInfo? disc, AlbumMetadata album, AppSettings settings)
    {
        if (disc is null) return "No audio CD has been read. Insert a disc, choose the correct drive, and click Read disc before Start rip.";
        if (disc.Tracks.Count == 0) return "The selected disc has no audio tracks. Insert an audio CD and click Read disc again.";
        if (string.IsNullOrWhiteSpace(album.Artist)) return "Album artist is empty. Enter an artist in Album details before starting the rip.";
        if (string.IsNullOrWhiteSpace(album.Album)) return "Album name is empty. Enter an album name in Album details before starting the rip.";
        if (album.Tracks.Count != disc.Tracks.Count) return $"Track list mismatch: the CD contains {disc.Tracks.Count} audio tracks but the album has {album.Tracks.Count}. Click Read disc to reload the tracks.";
        if (album.Tracks.Any(t => t.Number < 1 || t.Number > disc.Tracks.Count) || album.Tracks.Select(t => t.Number).Distinct().Count() != disc.Tracks.Count)
            return "The track numbers are missing, duplicated or out of range. Click Read disc to rebuild the track list.";
        if (string.IsNullOrWhiteSpace(settings.LocalStagingFolder)) return "No local staging folder is configured. Open Settings > Ripping, choose a local staging folder and save settings.";
        try
        {
            var folder = Path.GetFullPath(settings.LocalStagingFolder);
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".cdripper-write-test-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe)) { }
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"Cannot write to the local staging folder '{settings.LocalStagingFolder}': {ex.Message}. Choose a writable local folder in Settings.";
        }
        try { EncoderService.ResolveEncoder(settings.OutputFormat, settings); }
        catch (FileNotFoundException ex) { return $"Audio encoder unavailable: {ex.Message} Check the output format and encoder path in Settings > Ripping."; }
        catch (InvalidOperationException ex) { return $"Audio encoder configuration is invalid: {ex.Message} Check Settings > Ripping."; }
        return null;
    }

    public async Task<RipResult> RunAsync(DiscInfo disc, AlbumMetadata album, AppSettings settings, IProgress<RipProgress>? progress, Action<string>? stage, CancellationToken ct)
    {
        if (Validate(disc, album, settings) is { } problem) throw new InvalidOperationException(problem);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var albumFolder = Path.Combine(settings.LocalStagingFolder, PathSafety.Segment(album.Artist), PathSafety.Segment(album.Album) + " - " + stamp);
        var raw = Path.Combine(albumFolder, ".raw");
        Directory.CreateDirectory(albumFolder);
        var format = EncoderService.NormalizeFormat(settings.OutputFormat);
        var options = new RipOptions(settings.DriveReadOffset, settings.SecureMode, settings.SecureMode && settings.UseC2);
        stage?.Invoke("Reading audio from the CD\u2026");
        var rip = await _drive.RipToWaveAsync(disc, raw, options, progress, ct);
        string? hiddenWave = null;
        if (settings.RipHiddenTrack && disc.HasHiddenTrack)
        {
            stage?.Invoke("Reading the hidden track before track 1\u2026");
            hiddenWave = await _drive.RipHiddenTrackAsync(disc, raw, options, rip.Stats, progress, ct);
        }
        AccurateRipResult? accurateRip = null;
        if (settings.VerifyAccurateRip)
        {
            stage?.Invoke("Checking the rip against AccurateRip\u2026");
            accurateRip = await _accurateRip.VerifyAsync(disc, rip.Files, ct);
        }
        // Tracks with scratches that could not be read get "(87% recovered)" in their name and title.
        var damageNotes = BuildDamageNotes(disc, rip.Stats);
        stage?.Invoke($"Encoding to {format}\u2026");
        var outputs = await _encoder.EncodeAsync(rip.Files, album, albumFolder, settings, progress, ct, damageNotes);
        string? hiddenOutput = null;
        if (hiddenWave is not null)
        {
            var hidden = new TrackMetadata { Number = 0, Title = "Hidden Track", Artist = album.Artist };
            hiddenOutput = await _encoder.EncodeTrackAsync(hiddenWave, album, hidden, disc.Tracks.Count, albumFolder, settings, outputs.ToList(), ct);
        }
        try { Directory.Delete(raw, true); } catch (IOException) { }
        if (File.Exists(album.CoverPath))
        {
            var extension = Path.GetExtension(album.CoverPath).ToLowerInvariant();
            File.Copy(album.CoverPath, Path.Combine(albumFolder, "cover" + extension), true);
            if (extension is ".jpg" or ".jpeg") File.Copy(album.CoverPath, Path.Combine(albumFolder, "folder.jpg"), true);
        }
        RipLogWriter.WriteLog(albumFolder, disc, album, options, rip.Stats, accurateRip, outputs, format, hiddenOutput);
        RipLogWriter.WriteCue(albumFolder, album, outputs, hiddenOutput);
        await File.WriteAllTextAsync(Path.Combine(albumFolder, "album.json"), JsonSerializer.Serialize(album, new JsonSerializerOptions { WriteIndented = true }), ct);
        string? exported = null;
        if (settings.DestinationKind != DestinationKinds.None)
        {
            stage?.Invoke("Copying the album to your library\u2026");
            exported = await _export.ExportAsync(albumFolder, album, settings, progress, ct);
            if (exported is not null && !settings.KeepLocalCopy)
            {
                try { Directory.Delete(albumFolder, true); } catch (IOException) { }
            }
        }
        var verification = BuildTrackVerification(disc, accurateRip, rip.Stats, settings.SecureMode);
        var summary = accurateRip?.Message ?? "AccurateRip verification is turned off.";
        if (rip.Stats.TotalSuspectSectors > 0) summary += $" {rip.Stats.TotalSuspectSectors} sectors could not be read consistently; see rip.log.";
        if (damageNotes.Count > 0)
            summary += $" {damageNotes.Count} {(damageNotes.Count == 1 ? "track has" : "tracks have")} scratches the drive could not read. Those spots are silent, and the track names show how much of each was recovered.";
        if (hiddenOutput is not null) summary += " A hidden track before track 1 was saved as track 00.";
        return new RipResult(albumFolder, exported, outputs, hiddenOutput, accurateRip, rip.Stats, verification, summary);
    }

    /// <summary>The percentage of a track that was recovered. Rounds down and never says 100 for a damaged track.</summary>
    public static int RecoveredPercent(int unreadableSectors, int totalSectors) => TrackRipper.RecoveredPercent(unreadableSectors, totalSectors);

    /// <summary>A note such as "(87% recovered)" for each track that had unreadable sectors. Undamaged tracks are not listed.</summary>
    public static IReadOnlyDictionary<int, string> BuildDamageNotes(DiscInfo disc, RipStats stats)
    {
        var notes = new Dictionary<int, string>();
        foreach (var track in disc.Tracks)
        {
            var unreadable = stats.UnreadableSectorsByTrack.GetValueOrDefault(track.Number);
            if (unreadable > 0) notes[track.Number] = $"({RecoveredPercent(unreadable, track.SectorCount)}% recovered)";
        }
        return notes;
    }

    public static IReadOnlyDictionary<int, string> BuildTrackVerification(DiscInfo disc, AccurateRipResult? accurateRip, RipStats stats, bool secureMode)
    {
        var map = new Dictionary<int, string>();
        foreach (var track in disc.Tracks)
        {
            var parts = new List<string>();
            var result = accurateRip?.Tracks.FirstOrDefault(t => t.TrackNumber == track.Number);
            if (result is not null)
                parts.Add(result.Matched ? $"\u2713 AccurateRip ({result.Confidence})" : accurateRip!.DiscFound ? "\u2717 No AccurateRip match" : "Not in AccurateRip");
            var unreadable = stats.UnreadableSectorsByTrack.GetValueOrDefault(track.Number);
            if (unreadable > 0) parts.Add($"\u26a0 {RecoveredPercent(unreadable, track.SectorCount)}% recovered (damaged spots skipped)");
            if (stats.SuspectSectorsByTrack.TryGetValue(track.Number, out var suspect) && suspect > 0) parts.Add($"\u26a0 {suspect} suspect sectors");
            else if (secureMode && unreadable == 0) parts.Add("Secure read OK");
            map[track.Number] = string.Join(" \u00b7 ", parts);
        }
        return map;
    }
}
