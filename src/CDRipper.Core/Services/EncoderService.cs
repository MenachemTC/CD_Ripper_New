using CDRipper.Models;
using NAudio.Lame;

namespace CDRipper.Services;

/// <summary>Encodes ripped WAV files to the chosen format and tags them.</summary>
public sealed class EncoderService
{
    private const long MaxEmbeddedCoverBytes = 1_500_000;
    private static readonly object LameLock = new();
    private static bool _lameLoaded;

    public static string BundledFlacPath => Path.Combine(AppContext.BaseDirectory, "tools", "flac.exe");

    public static string Extension(string format) => format.ToUpperInvariant() switch
    {
        "MP3" => ".mp3",
        "OPUS" => ".opus",
        "WAV" => ".wav",
        _ => ".flac",
    };

    public static string NormalizeFormat(string? format)
        => OutputFormats.All.FirstOrDefault(f => f.Equals(format, StringComparison.OrdinalIgnoreCase)) ?? OutputFormats.Flac;

    /// <summary>
    /// Encodes tracks 1..N (the WAV list is in disc order). Several tracks are encoded at the same time.
    /// <paramref name="damageNotes"/> maps a track number to a note such as "(87% recovered)" that is added to its name and title.
    /// </summary>
    public async Task<IReadOnlyList<string>> EncodeAsync(IReadOnlyList<string> waveFiles, AlbumMetadata album, string destination, AppSettings settings, IProgress<RipProgress>? progress, CancellationToken ct, IReadOnlyDictionary<int, string>? damageNotes = null)
    {
        var format = NormalizeFormat(settings.OutputFormat);
        Directory.CreateDirectory(destination);

        // Work out every file name first, so tracks encoded at the same time can never choose the same name.
        var plan = new List<(string Wave, TrackMetadata Track, string Output)>();
        var planned = new List<string>();
        for (var i = 0; i < waveFiles.Count; i++)
        {
            var number = i + 1;
            var track = album.Tracks.FirstOrDefault(x => x.Number == number)
                ?? new TrackMetadata { Number = number, Title = $"Track {number:00}", Artist = album.Artist };
            if (damageNotes is not null && damageNotes.TryGetValue(number, out var note)) track = WithNote(track, note);
            var output = UniquePath(destination, FileNamer.Format(settings.FileNameTemplate, album, track, waveFiles.Count), Extension(format), number, planned);
            planned.Add(output);
            plan.Add((waveFiles[i], track, output));
        }

        progress?.Report(new RipProgress(1, Math.Max(1, waveFiles.Count), 0, $"Encoding {waveFiles.Count} tracks to {format}"));
        var done = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Parallelism(format), CancellationToken = ct };
        await Parallel.ForEachAsync(plan, options, async (item, token) =>
        {
            await EncodeToAsync(item.Wave, item.Output, album, item.Track, waveFiles.Count, settings, token);
            var finished = Interlocked.Increment(ref done);
            progress?.Report(new RipProgress(finished, waveFiles.Count, 100, $"Encoded {finished} of {waveFiles.Count} tracks to {format}"));
        });
        return planned;
    }

    /// <summary>Encodes one track. <paramref name="alreadyWritten"/> is used to avoid duplicate file names.</summary>
    public async Task<string> EncodeTrackAsync(string waveFile, AlbumMetadata album, TrackMetadata track, int trackTotal, string destination, AppSettings settings, IReadOnlyCollection<string> alreadyWritten, CancellationToken ct)
    {
        var format = NormalizeFormat(settings.OutputFormat);
        Directory.CreateDirectory(destination);
        var output = UniquePath(destination, FileNamer.Format(settings.FileNameTemplate, album, track, trackTotal), Extension(format), track.Number, alreadyWritten);
        await EncodeToAsync(waveFile, output, album, track, trackTotal, settings, ct);
        return output;
    }

    private static async Task EncodeToAsync(string waveFile, string output, AlbumMetadata album, TrackMetadata track, int trackTotal, AppSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var format = NormalizeFormat(settings.OutputFormat);
        var encoder = ResolveEncoder(format, settings);
        var cover = EmbeddableCover(album.CoverPath);

        if (format == OutputFormats.Wav)
        {
            File.Copy(waveFile, output, overwrite: false);
        }
        else if (format == OutputFormats.Mp3 && encoder is null)
        {
            await Task.Run(() => EncodeMp3(waveFile, output, album, track, trackTotal, cover, settings.Mp3BitRate), ct);
        }
        else
        {
            var args = format switch
            {
                OutputFormats.Mp3 => Mp3Args(album, track, trackTotal, cover, waveFile, output),
                OutputFormats.Opus => OpusArgs(album, track, trackTotal, cover, waveFile, output),
                _ => FlacArgs(album, track, trackTotal, cover, waveFile, output),
            };
            await ProcessRunner.RunAsync(encoder!, args, $"{format} encoder", ct);
        }

        if (!File.Exists(output) || new FileInfo(output).Length == 0) throw new IOException($"The {format} encoder did not produce {Path.GetFileName(output)}.");
    }

    private static int Parallelism(string format)
        => format == OutputFormats.Wav ? 1 : Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    private static TrackMetadata WithNote(TrackMetadata track, string note)
    {
        var title = string.IsNullOrWhiteSpace(track.Title) ? $"Track {track.Number:00}" : track.Title;
        return new TrackMetadata { Number = track.Number, Title = $"{title} {note}", Artist = track.Artist, Duration = track.Duration };
    }

    /// <summary>
    /// Encodes a WAV to MP3 with the LAME encoder that ships with the app, writing the tags and cover art.
    /// Nothing has to be installed.
    /// </summary>
    internal static void EncodeMp3(string waveFile, string output, AlbumMetadata album, TrackMetadata track, int total, string? coverPath, int bitRate)
    {
        LoadLame();
        var year = album.Date.Length >= 4 ? album.Date[..4] : "";
        var tag = new ID3TagData
        {
            Title = string.IsNullOrWhiteSpace(track.Title) ? $"Track {track.Number:00}" : track.Title,
            Artist = ArtistOf(album, track),
            Album = album.Album,
            Year = year.Length > 0 ? year : null,
            Track = track.Number > 0 ? $"{track.Number}/{total}" : null,
            AlbumArtist = string.IsNullOrWhiteSpace(album.Artist) ? null : album.Artist,
        };
        if (coverPath is not null)
        {
            try
            {
                if (new FileInfo(coverPath).Length <= MaxEmbeddedCoverBytes) tag.AlbumArt = File.ReadAllBytes(coverPath);
            }
            catch (IOException) { }
        }
        using var reader = new NAudio.Wave.WaveFileReader(waveFile);
        using var writer = new LameMP3FileWriter(output, reader.WaveFormat, Math.Clamp(bitRate, 96, 320), tag);
        reader.CopyTo(writer);
    }

    private static void LoadLame()
    {
        if (_lameLoaded) return;
        lock (LameLock)
        {
            if (_lameLoaded) return;
            try { LameDLL.LoadNativeDLL(new[] { AppContext.BaseDirectory }); }
            catch (Exception) { /* The default search order is tried next. */ }
            _lameLoaded = true;
        }
    }

    /// <summary>The external encoder to run, or null when the format is encoded without one (WAV, or MP3 with the built-in encoder).</summary>
    internal static string? ResolveEncoder(string format, AppSettings settings)
    {
        switch (NormalizeFormat(format))
        {
            case OutputFormats.Wav:
                return null;
            case OutputFormats.Mp3:
                return !string.IsNullOrWhiteSpace(settings.Mp3EncoderPath) && File.Exists(settings.Mp3EncoderPath) ? settings.Mp3EncoderPath : null;
            case OutputFormats.Opus:
                if (File.Exists(settings.OpusEncoderPath)) return settings.OpusEncoderPath;
                throw new FileNotFoundException("Opus output needs opusenc.exe from opus-tools. Download it and choose it in Settings → Ripping.");
            default:
                if (File.Exists(BundledFlacPath)) return BundledFlacPath;
                throw new FileNotFoundException("The FLAC encoder is missing. Reinstall CD Ripper using the complete installer.", BundledFlacPath);
        }
    }

    private static string ArtistOf(AlbumMetadata album, TrackMetadata track) => string.IsNullOrWhiteSpace(track.Artist) ? album.Artist : track.Artist;

    private static string? EmbeddableCover(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" ? path : null;
    }

    internal static List<string> FlacArgs(AlbumMetadata album, TrackMetadata track, int total, string? cover, string input, string output)
    {
        var args = new List<string> { "-8", "-f", "--silent", "--verify" };
        void Tag(string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) args.Add($"--tag={key}={value}"); }
        Tag("TITLE", track.Title);
        Tag("ARTIST", ArtistOf(album, track));
        Tag("ALBUM", album.Album);
        Tag("ALBUMARTIST", album.Artist);
        Tag("TRACKNUMBER", track.Number.ToString());
        Tag("TRACKTOTAL", total.ToString());
        Tag("DATE", album.Date);
        Tag("LABEL", album.Label);
        Tag("CATALOGNUMBER", album.CatalogNumber);
        Tag("BARCODE", album.Barcode);
        Tag("MUSICBRAINZ_ALBUMID", album.ReleaseId);
        if (cover is not null) args.Add($"--picture={cover}");
        args.Add($"--output-name={output}");
        args.Add(input);
        return args;
    }

    internal static List<string> Mp3Args(AlbumMetadata album, TrackMetadata track, int total, string? cover, string input, string output)
    {
        var args = new List<string> { "-V", "0", "--quiet", "--add-id3v2" };
        void Opt(string flag, string? value) { if (!string.IsNullOrWhiteSpace(value)) { args.Add(flag); args.Add(value); } }
        Opt("--tt", track.Title);
        Opt("--ta", ArtistOf(album, track));
        Opt("--tl", album.Album);
        Opt("--ty", album.Date.Length >= 4 ? album.Date[..4] : "");
        Opt("--tn", $"{track.Number}/{total}");
        Opt("--tv", string.IsNullOrWhiteSpace(album.Artist) ? null : $"TPE2={album.Artist}");
        Opt("--ti", cover);
        args.Add(input);
        args.Add(output);
        return args;
    }

    internal static List<string> OpusArgs(AlbumMetadata album, TrackMetadata track, int total, string? cover, string input, string output)
    {
        var args = new List<string> { "--quiet", "--bitrate", "160" };
        void Opt(string flag, string? value) { if (!string.IsNullOrWhiteSpace(value)) { args.Add(flag); args.Add(value); } }
        Opt("--title", track.Title);
        Opt("--artist", ArtistOf(album, track));
        Opt("--album", album.Album);
        Opt("--date", album.Date);
        Opt("--tracknumber", track.Number.ToString());
        Opt("--comment", $"TRACKTOTAL={total}");
        Opt("--comment", string.IsNullOrWhiteSpace(album.Artist) ? null : $"ALBUMARTIST={album.Artist}");
        Opt("--comment", string.IsNullOrWhiteSpace(album.ReleaseId) ? null : $"MUSICBRAINZ_ALBUMID={album.ReleaseId}");
        Opt("--picture", cover);
        args.Add(input);
        args.Add(output);
        return args;
    }

    private static string UniquePath(string folder, string baseName, string extension, int number, IReadOnlyCollection<string> existing)
    {
        var path = Path.Combine(folder, baseName + extension);
        return existing.Contains(path, StringComparer.OrdinalIgnoreCase) || File.Exists(path)
            ? Path.Combine(folder, $"{baseName} ({number}){extension}")
            : path;
    }
}
