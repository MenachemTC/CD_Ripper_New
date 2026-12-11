using System.Text;
using System.Text.Json;
using CDRipper.Models;
using CDRipper.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

var failures = new List<string>();
var passed = 0;

void Test(string name, Action action)
{
    try { action(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures.Add($"FAIL {name}: {ex.Message}"); Console.Error.WriteLine(failures[^1]); }
}

void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected '{expected}', got '{actual}'.");
}

void True(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

T Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T ex) { return ex; }
    throw new Exception($"Expected {typeof(T).Name}");
}

string TempDir()
{
    var path = Path.Combine(Path.GetTempPath(), "cdripper-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
}

// ---- Metadata & paths ----
Test("official metadata wins and AI fills blanks", () =>
{
    var official = new AlbumMetadata { Artist = "Official Artist", Album = "", Label = "Official Label", Tracks = new([new TrackMetadata { Number = 1, Title = "Official One" }]) };
    var ai = new AlbumMetadata { Artist = "AI Artist", Album = "AI Album", Label = "AI Label", Tracks = new([new TrackMetadata { Number = 1, Title = "AI One" }, new TrackMetadata { Number = 2, Title = "AI Two" }]) };
    var result = MetadataMerger.Merge(official, ai, 2);
    Equal("Official Artist", result.Artist);
    Equal("AI Album", result.Album);
    Equal("Official Label", result.Label);
    Equal("Official One", result.Tracks[0].Title);
    Equal("AI Two", result.Tracks[1].Title);
    True(result.SourceSummary.StartsWith("MusicBrainz"), result.SourceSummary);
});
Test("merge with no metadata still creates one row per disc track", () =>
{
    var result = MetadataMerger.Merge(null, null, 3);
    Equal(3, result.Tracks.Count);
    Equal(3, result.Tracks[2].Number);
    Equal("", result.SourceSummary);
});
Test("unsafe path characters are replaced", () =>
{
    var value = PathSafety.Segment("  Album: A/B?  ");
    True(!value.Contains(':') && !value.Contains('/') && !value.Contains('?'), value);
});
Test("reserved Windows name is escaped", () => Equal("_CON", PathSafety.Segment("CON")));
Test("empty path segment uses fallback", () => Equal("Unknown Artist", PathSafety.Segment("  ...  ", "Unknown Artist")));
Test("file name template fills placeholders", () =>
    Equal("03 - A - Song", FileNamer.Format("{track:00} - {artist} - {title}", new AlbumMetadata { Artist = "A" }, new TrackMetadata { Number = 3, Title = "Song" }, 10)));
Test("blank template falls back to default", () =>
    Equal("07 - Song", FileNamer.Format("", new AlbumMetadata(), new TrackMetadata { Number = 7, Title = "Song" }, 10)));
Test("blank title becomes Track NN", () =>
    Equal("04 - Track 04", FileNamer.Format(null, new AlbumMetadata(), new TrackMetadata { Number = 4 }, 10)));
Test("hidden track is named track 00", () =>
    Equal("00 - Hidden Track", FileNamer.Format(null, new AlbumMetadata(), new TrackMetadata { Number = 0, Title = "Hidden Track" }, 10)));

// ---- Settings ----
Test("default web addresses are absolute and well formed", () =>
{
    var settings = new AppSettings();
    Equal("musicbrainz.org", new Uri(settings.MusicBrainzBaseUrl).Host);
    Equal("coverartarchive.org", new Uri(settings.CoverArtBaseUrl).Host);
    foreach (var preset in AiProviders.All)
    {
        if (preset.DefaultBaseUrl.Length > 0) True(Uri.TryCreate(preset.DefaultBaseUrl, UriKind.Absolute, out _), $"{preset.Name} base URL invalid");
        if (preset.KeyPageUrl.Length > 0) True(Uri.TryCreate(preset.KeyPageUrl, UriKind.Absolute, out _), $"{preset.Name} key page invalid");
    }
});
Test("DPAPI round-trips a secret", () =>
{
    var protectedText = DpapiService.Protect("sk-test-1234567890");
    True(!protectedText.Contains("sk-test"), "secret stored in clear text");
    Equal("sk-test-1234567890", DpapiService.Unprotect(protectedText));
    Equal("", DpapiService.Protect(""));
});
Test("settings save and load keep the key encrypted on disk", () =>
{
    var dir = TempDir();
    var store = new SettingsStore(Path.Combine(dir, "settings.json"));
    store.Save(new AppSettings { ApiKey = "secret-key-value", AiProvider = "Anthropic", UseC2 = true, BatchMode = true });
    True(!File.ReadAllText(store.FilePath).Contains("secret-key-value"), "API key written in clear text");
    var loaded = store.Load();
    Equal("secret-key-value", loaded.ApiKey);
    Equal("Anthropic", loaded.AiProvider);
    True(loaded.UseC2 && loaded.BatchMode, "new options not saved");
    Equal(null, store.LoadWarning);
});
Test("corrupt settings are backed up, not lost", () =>
{
    var dir = TempDir();
    var store = new SettingsStore(Path.Combine(dir, "settings.json"));
    File.WriteAllText(store.FilePath, "{ not json");
    store.Load();
    True(store.LoadWarning is not null, "no warning");
    True(Directory.GetFiles(dir, "settings.corrupt-*.json").Length == 1, "no backup");
});
Test("1.x settings with NFS migrate to the NFS destination", () =>
{
    var dir = TempDir();
    var store = new SettingsStore(Path.Combine(dir, "settings.json"));
    File.WriteAllText(store.FilePath, """{"NfsServer":"nas","NfsExport":"/music","OutputFormat":"FLAC"}""");
    var loaded = store.Load();
    Equal(DestinationKinds.Nfs, loaded.DestinationKind);
    Equal(AppSettings.CurrentVersion, loaded.SettingsVersion);
    True(loaded.RipHiddenTrack, "new default not applied");
});
Test("2.0 settings keep a deliberately empty destination", () =>
{
    var settings = new AppSettings { SettingsVersion = 2, NfsServer = "nas", DestinationKind = DestinationKinds.None };
    SettingsStore.Migrate(settings);
    Equal(DestinationKinds.None, settings.DestinationKind);
});
Test("older settings switch to MP3 and quick ripping once", () =>
{
    var old = new AppSettings { SettingsVersion = 3, OutputFormat = OutputFormats.Flac, SecureMode = true };
    SettingsStore.Migrate(old);
    Equal(OutputFormats.Mp3, old.OutputFormat);
    True(!old.SecureMode, "secure mode should be off after the migration");
    Equal(AppSettings.CurrentVersion, old.SettingsVersion);
    var current = new AppSettings { SettingsVersion = AppSettings.CurrentVersion, OutputFormat = OutputFormats.Flac, SecureMode = true };
    SettingsStore.Migrate(current);
    Equal(OutputFormats.Flac, current.OutputFormat);
    True(current.SecureMode, "choices made after the migration must be kept");
});
Test("new installs default to MP3 and quick ripping", () =>
{
    var settings = new AppSettings();
    Equal(OutputFormats.Mp3, settings.OutputFormat);
    True(!settings.SecureMode, "quick ripping expected");
    Equal(192, settings.Mp3BitRate);
});

// ---- AI ----
Test("fenced AI JSON is parsed", () =>
{
    var value = AiResponseParser.Parse("""
```json
{"artist":"A","album":"B","tracks":[{"number":1,"title":"Song","artist":"A"}]}
```
""");
    Equal("A", value.Artist);
    Equal("Song", value.Tracks[0].Title);
});
Test("AI JSON with chatter, string numbers and duplicates is cleaned", () =>
{
    var value = AiResponseParser.Parse("Sure! {\"Artist\":\"X\",\"tracks\":[{\"number\":\"2\",\"title\":\"Two\"},{\"number\":1,\"title\":\"One\"},{\"number\":1,\"title\":\"Dup\"}]} Hope that helps.");
    Equal("X", value.Artist);
    Equal(2, value.Tracks.Count);
    Equal("One", value.Tracks[0].Title);
});
Test("AI answer without JSON gives a friendly error", () => Throws<AiServiceException>(() => AiResponseParser.Parse("I can't read this image.")));
Test("provider names saved by older versions still load", () =>
{
    Equal("OpenAI", AiProviders.Find("OpenAI compatible").Name);
    Equal("Google Gemini", AiProviders.Find("Gemini").Name);
});
Test("leftover URL from another provider is ignored", () =>
    Equal("api.anthropic.com", AiProviders.ResolveBaseUrl(AiProviders.Find("Anthropic"), WebAddress.Https("api.openai.com/v1")).Host));
Test("plain http is refused for remote AI servers", () =>
    Throws<AiServiceException>(() => AiProviders.ResolveBaseUrl(AiProviders.Find("Custom (OpenAI-compatible)"), WebAddress.Http("example.com/v1"))));
Test("http is allowed for local servers", () =>
    Equal("localhost", AiProviders.ResolveBaseUrl(AiProviders.Find("Ollama (local)"), "").Host));
Test("Azure endpoint gets the OpenAI v1 path", () =>
    Equal(WebAddress.Https("x.openai.azure.com/openai/v1"), AiProviders.ResolveBaseUrl(AiProviders.Find("Azure OpenAI"), WebAddress.Https("x.openai.azure.com")).ToString()));
Test("API keys are redacted from provider error messages", () =>
{
    var message = AiMetadataService.ExtractErrorMessage("{\"error\":{\"message\":\"Bad key sk-abcdef123456\"}}", "sk-abcdef123456");
    Equal("Bad key [redacted]", message);
});

// ---- Images ----
string WritePng(int width, int height, byte r, byte g, byte b)
{
    var path = Path.Combine(TempDir(), "cover.png");
    var pixels = new byte[width * height * 4];
    for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255; }
    using var stream = new InMemoryRandomAccessStream();
    var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask().GetAwaiter().GetResult();
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
    encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
    var bytes = new byte[stream.Size];
    using (var reader = new DataReader(stream.GetInputStreamAt(0)))
    {
        reader.LoadAsync((uint)stream.Size).AsTask().GetAwaiter().GetResult();
        reader.ReadBytes(bytes);
    }
    File.WriteAllBytes(path, bytes);
    return path;
}
Test("large photos are resized to 1600px JPEG", () =>
{
    var path = WritePng(3200, 2000, 200, 30, 30);
    var prepared = ImagePreparer.PrepareAsync(path).GetAwaiter().GetResult();
    Equal("image/jpeg", prepared.MediaType);
    using var stream = new InMemoryRandomAccessStream();
    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
    {
        writer.WriteBytes(prepared.Bytes);
        writer.StoreAsync().AsTask().GetAwaiter().GetResult();
        writer.DetachStream();
    }
    stream.Seek(0);
    var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
    Equal(1600u, decoder.PixelWidth);
    Equal(1000u, decoder.PixelHeight);
});
Test("cover accent colour follows the artwork", () =>
{
    var accent = CoverPalette.GetAccentAsync(WritePng(64, 64, 220, 20, 20)).GetAwaiter().GetResult();
    True(accent is { } c && c.R > c.G + 60 && c.R > c.B + 60, $"expected a red accent, got {accent}");
});

// ---- Disc, TOC & drive ----
var twoTrackDisc = new DiscInfo
{
    FirstTrack = 1, LastTrack = 2, LeadOutLba = 30000,
    Tracks = [new DiscTrack { Number = 1, StartLba = 0, EndLba = 15000 }, new DiscTrack { Number = 2, StartLba = 15000, EndLba = 30000 }],
};
byte[] BuildToc(byte first, byte last, params (int Control, int Number, int Lba)[] entries)
{
    var toc = new byte[804];
    toc[2] = first; toc[3] = last;
    for (var i = 0; i < entries.Length; i++)
    {
        var o = 4 + i * 8;
        var msf = entries[i].Lba + 150;
        toc[o + 1] = (byte)entries[i].Control; toc[o + 2] = (byte)entries[i].Number;
        toc[o + 5] = (byte)(msf / 75 / 60); toc[o + 6] = (byte)(msf / 75 % 60); toc[o + 7] = (byte)(msf % 75);
    }
    return toc;
}
Test("MusicBrainz disc ID has expected URL-safe length", () =>
{
    var id = DiscIdService.Calculate(1, 2, 30000, twoTrackDisc.Tracks);
    Equal(28, id.Length);
    True(!id.Contains('+') && !id.Contains('/') && !id.Contains('='), id);
});
Test("MusicBrainz TOC string", () => Equal("1+2+30150+150+15150", DiscIdService.BuildToc(twoTrackDisc)));
Test("Enhanced CD: data track is skipped and lead-out moved back 11400 sectors", () =>
{
    var toc = BuildToc(1, 3, (0, 1, 0), (0, 2, 20000), (4, 3, 60000), (4, 0xAA, 80000));
    var disc = CdDriveService.ParseToc(toc, 4 + 4 * 8, "D:");
    Equal(2, disc.Tracks.Count);
    Equal(60000 - 11400, disc.LeadOutLba);
    Equal(60000 - 11400, disc.Tracks[1].EndLba);
});
Test("hidden track one audio is detected from a long first pregap", () =>
{
    var toc = BuildToc(1, 2, (0, 1, 2250), (0, 2, 20000), (0, 0xAA, 40000));
    var disc = CdDriveService.ParseToc(toc, 4 + 3 * 8, "D:");
    True(disc.HasHiddenTrack, "HTOA not detected");
    Equal(2250, disc.HiddenTrackSectors);
    True(!twoTrackDisc.HasHiddenTrack, "normal disc flagged as HTOA");
});
Test("data-only disc is rejected", () =>
    Throws<InvalidDataException>(() => CdDriveService.ParseToc(BuildToc(1, 1, (4, 1, 0), (4, 0xAA, 1000)), 4 + 2 * 8, "D:")));
Test("drive model is read from the storage descriptor", () =>
{
    var descriptor = new byte[128];
    BitConverter.GetBytes(40).CopyTo(descriptor, 12); // vendor offset
    BitConverter.GetBytes(60).CopyTo(descriptor, 16); // product offset
    Encoding.ASCII.GetBytes("HL-DT-ST\0").CopyTo(descriptor, 40);
    Encoding.ASCII.GetBytes("BD-RE  WH16NS60 \0").CopyTo(descriptor, 60);
    Equal("HL-DT-ST BD-RE  WH16NS60", CdDriveService.ParseDeviceDescriptor(descriptor, descriptor.Length));
});
Test("READ CD request asks for CD-DA with C2 pointers", () =>
{
    var request = CdDriveService.BuildReadCdWithC2Request(0x01020304, 20, 20 * 2646);
    Equal(56, BitConverter.ToUInt16(request, 0));
    Equal((byte)12, request[6]);
    Equal((byte)1, request[8]);
    Equal(20u * 2646, BitConverter.ToUInt32(request, 12));
    Equal(60u, BitConverter.ToUInt32(request, 32));
    Equal((byte)0xBE, request[36]);
    Equal((byte)0x04, request[37]);
    Equal((byte)0x01, request[38]);
    Equal((byte)0x04, request[41]);
    Equal((byte)20, request[44]);
    Equal((byte)0x12, request[45]);
});

// ---- MP3 / data discs ----
Test("a data disc error is recognised so MP3 discs can be copied instead", () =>
{
    var error = Throws<InvalidDataException>(() => CdDriveService.ParseToc(BuildToc(1, 1, (4, 1, 0), (4, 0xAA, 1000)), 4 + 2 * 8, "D:"));
    True(DataDiscService.IsDataDiscError(error), error.Message);
    True(!DataDiscService.IsDataDiscError(new InvalidDataException("This disc has no tracks.")), "other disc errors must not be treated as data discs");
    True(!DataDiscService.IsDataDiscError(new InvalidOperationException("This is a data disc")), "only table-of-contents errors count");
});
Test("music files are found on a data disc and other files are ignored", () =>
{
    var disc = TempDir();
    Directory.CreateDirectory(Path.Combine(disc, "Rock"));
    File.WriteAllText(Path.Combine(disc, "02 - Two.MP3"), "b");
    File.WriteAllText(Path.Combine(disc, "Rock", "01 - One.mp3"), "a");
    File.WriteAllText(Path.Combine(disc, "readme.txt"), "x");
    File.WriteAllText(Path.Combine(disc, "cover.jpg"), "x");
    var files = DataDiscService.ScanFolder(disc, CancellationToken.None);
    Equal(2, files.Count);
    Equal("02 - Two.MP3", files[0].RelativePath);
    Equal(Path.Combine("Rock", "01 - One.mp3"), files[1].RelativePath);
    Equal(2L, files.Sum(f => f.Length));
});
Test("a folder with no music files gives an empty list", () =>
{
    var disc = TempDir();
    File.WriteAllText(Path.Combine(disc, "setup.exe"), "x");
    File.WriteAllText(Path.Combine(disc, "notes.txt"), "x");
    Equal(0, DataDiscService.ScanFolder(disc, CancellationToken.None).Count);
});
Test("MP3 disc files are copied to the library with their folders kept", () =>
{
    var disc = TempDir();
    Directory.CreateDirectory(Path.Combine(disc, "Rock"));
    File.WriteAllText(Path.Combine(disc, "Rock", "01 - One.mp3"), "audio-one");
    File.WriteAllText(Path.Combine(disc, "02 - Two.mp3"), "audio-two");
    File.WriteAllText(Path.Combine(disc, "readme.txt"), "not music");
    var found = DataDiscService.ScanFolder(disc, CancellationToken.None);
    var library = TempDir();
    var settings = new AppSettings { DestinationKind = DestinationKinds.Folder, DestinationFolder = library };
    var album = new AlbumMetadata { Artist = "MP3 Discs", Album = "Road Trip" };
    var final = new ExportService().ExportFilesAsync(found, album, settings, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal(Path.Combine(library, "MP3 Discs", "Road Trip"), final);
    Equal("audio-one", File.ReadAllText(Path.Combine(final, "Rock", "01 - One.mp3")));
    Equal("audio-two", File.ReadAllText(Path.Combine(final, "02 - Two.mp3")));
    True(!File.Exists(Path.Combine(final, "readme.txt")), "non-music file was copied");
    True(!Directory.EnumerateDirectories(Path.Combine(library, "MP3 Discs"), ".partial-*").Any(), "partial folder left behind");
    var second = new ExportService().ExportFilesAsync(found, album, settings, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal(Path.Combine(library, "MP3 Discs", "Road Trip (2)"), second);
});
Test("MP3 disc files go to the local music folder when no library is set", () =>
{
    var disc = TempDir();
    File.WriteAllText(Path.Combine(disc, "Song.mp3"), "song");
    var staging = TempDir();
    var settings = new AppSettings { DestinationKind = DestinationKinds.None, LocalStagingFolder = staging };
    var found = DataDiscService.ScanFolder(disc, CancellationToken.None);
    var final = new ExportService().ExportFilesAsync(found, new AlbumMetadata { Artist = "MP3 Discs", Album = "Disc" }, settings, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal(Path.Combine(staging, "MP3 Discs", "Disc"), final);
    True(File.Exists(Path.Combine(final, "Song.mp3")), "song not copied");
});

// ---- Scratched discs and speed ----
byte[] RipToBytes(FakeDisc disc, DiscTrack track, int leadOut, RipOptions options, RipStats stats)
{
    var path = Path.Combine(TempDir(), "track.wav");
    TrackRipper.RipTrack(disc, leadOut, track, options, stats, path, 1, 1, null, CancellationToken.None);
    return File.ReadAllBytes(path)[WaveFile.HeaderBytes..];
}
byte[] ExpectedAudio(int startSector, int sectors, int offsetSamples, int leadOut)
{
    var result = new byte[sectors * FakeDisc.SectorSize];
    var start = (long)startSector * FakeDisc.SectorSize + (long)offsetSamples * 4;
    for (var i = 0; i < result.Length; i++)
    {
        var position = start + i;
        if (position < 0) continue;
        var sector = (int)(position / FakeDisc.SectorSize);
        if (sector >= leadOut) continue;
        result[i] = FakeDisc.ByteAt(sector, (int)(position % FakeDisc.SectorSize));
    }
    return result;
}
DiscTrack OneTrack(int start, int end, int number = 1) => new() { Number = number, StartLba = start, EndLba = end };

Test("a clean quick rip reads every sector once and matches the disc", () =>
{
    var disc = new FakeDisc();
    var stats = new RipStats();
    var body = RipToBytes(disc, OneTrack(0, 100), 100, new RipOptions(0, false), stats);
    True(body.AsSpan().SequenceEqual(ExpectedAudio(0, 100, 0, 100)), "audio does not match the disc");
    Equal(100, disc.SectorsRead);
    Equal(0, disc.BustCalls);
    Equal(0, stats.TotalUnreadableSectors);
});
Test("a clean secure rip reads twice in order and flushes the cache once per track", () =>
{
    var disc = new FakeDisc();
    var stats = new RipStats();
    var body = RipToBytes(disc, OneTrack(0, 100), 100, new RipOptions(0, true), stats);
    True(body.AsSpan().SequenceEqual(ExpectedAudio(0, 100, 0, 100)), "audio does not match the disc");
    Equal(200, disc.SectorsRead);
    Equal(1, disc.BustCalls);
    Equal(0, stats.TotalSuspectSectors);
    Equal(0, stats.TotalUnreadableSectors);
});
Test("read offset shifts the audio and pads the ends with silence", () =>
{
    foreach (var secure in new[] { false, true })
    foreach (var offset in new[] { 100, -100 })
    {
        var body = RipToBytes(new FakeDisc(), OneTrack(0, 40), 40, new RipOptions(offset, secure), new RipStats());
        True(body.AsSpan().SequenceEqual(ExpectedAudio(0, 40, offset, 40)), $"offset {offset} (secure {secure}) audio does not match");
    }
});
Test("a scratch is replaced by silence and the rest of the track survives", () =>
{
    foreach (var secure in new[] { false, true })
    {
        var disc = new FakeDisc();
        for (var s = 30; s < 40; s++) disc.BadSectors.Add(s);
        var stats = new RipStats();
        var body = RipToBytes(disc, OneTrack(0, 100), 100, new RipOptions(0, secure), stats);
        Equal(100 * FakeDisc.SectorSize, body.Length);
        var expected = ExpectedAudio(0, 100, 0, 100);
        var silent = 0;
        for (var s = 0; s < 100; s++)
        {
            var got = body.AsSpan(s * FakeDisc.SectorSize, FakeDisc.SectorSize);
            if (got.IndexOfAnyExcept((byte)0) < 0)
            {
                silent++;
                continue;
            }
            True(got.SequenceEqual(expected.AsSpan(s * FakeDisc.SectorSize, FakeDisc.SectorSize)), $"sector {s} was damaged (secure {secure})");
        }
        for (var s = 30; s < 40; s++)
            True(body.AsSpan(s * FakeDisc.SectorSize, FakeDisc.SectorSize).IndexOfAnyExcept((byte)0) < 0, $"unreadable sector {s} was not silent");
        True(silent >= 10 && silent <= 30, $"{silent} sectors were silenced for a 10 sector scratch");
        Equal(silent, stats.UnreadableSectorsByTrack[1]);
        Equal(0, stats.TotalSuspectSectors);
    }
});
Test("a drive that stops responding ends the rip with a clear error instead of hanging", () =>
{
    var disc = new FakeDisc { AllBad = true };
    var stats = new RipStats();
    var gaveUp = false;
    for (var t = 1; t <= 6 && !gaveUp; t++)
    {
        try { RipToBytes(disc, OneTrack((t - 1) * 5000, t * 5000, t), 30000, new RipOptions(0, false), stats); }
        catch (IOException ex)
        {
            gaveUp = true;
            True(ex.Message.Contains("stopped"), ex.Message);
        }
    }
    True(gaveUp, "the rip never gave up");
});
Test("secure mode votes out a glitch that appears in only one read", () =>
{
    var disc = new FakeDisc { Tamper = (lba, number, data) => { if (lba == 40 && number == 1) data[10] ^= 0xFF; return data; } };
    var stats = new RipStats();
    var body = RipToBytes(disc, OneTrack(0, 100), 100, new RipOptions(0, true), stats);
    True(body.AsSpan().SequenceEqual(ExpectedAudio(0, 100, 0, 100)), "the glitch was kept");
    Equal(1, stats.RereadBlocks);
    Equal(0, stats.TotalSuspectSectors);
});
Test("a glitch that never repeats is flagged as suspect, not silently accepted", () =>
{
    var disc = new FakeDisc { Tamper = (lba, number, data) => { if (lba == 40) data[0] ^= (byte)number; return data; } };
    var stats = new RipStats();
    RipToBytes(disc, OneTrack(0, 100), 100, new RipOptions(0, true), stats);
    Equal(1, stats.RereadBlocks);
    Equal(20, stats.SuspectSectorsByTrack[1]);
});
Test("recovered percentage rounds down and never claims 100 for a damaged track", () =>
{
    Equal(100, RipPipeline.RecoveredPercent(0, 1000));
    Equal(99, RipPipeline.RecoveredPercent(1, 1000));
    Equal(50, RipPipeline.RecoveredPercent(500, 1000));
    Equal(0, RipPipeline.RecoveredPercent(1000, 1000));
    Equal(0, RipPipeline.RecoveredPercent(5000, 1000));
});
Test("only damaged tracks get a damage note", () =>
{
    var stats = new RipStats();
    stats.UnreadableSectorsByTrack[2] = 7500;
    var notes = RipPipeline.BuildDamageNotes(twoTrackDisc, stats);
    Equal(1, notes.Count);
    Equal("(50% recovered)", notes[2]);
});
Test("per-track verification text mentions recovered percentage for damaged tracks", () =>
{
    var stats = new RipStats();
    stats.UnreadableSectorsByTrack[1] = 1500;
    var map = RipPipeline.BuildTrackVerification(twoTrackDisc, null, stats, secureMode: true);
    True(map[1].Contains("90% recovered"), map[1]);
    True(!map[1].Contains("Secure read OK"), map[1]);
    Equal("Secure read OK", map[2]);
});

// ---- Album cover search ----
string ItunesJson(params (string Artist, string Album, int Tracks, string Art)[] items) =>
    JsonSerializer.Serialize(new
    {
        resultCount = items.Length,
        results = items.Select(i => new { wrapperType = "collection", artistName = i.Artist, collectionName = i.Album, trackCount = i.Tracks, artworkUrl100 = i.Art }).ToArray(),
    });
Test("iTunes results are read and the artwork is requested in full size", () =>
{
    var art = WebAddress.Https("is1-ssl.mzstatic.com/image/thumb/Music/ab/cd/source/100x100bb.jpg");
    using var doc = JsonDocument.Parse(ItunesJson(("Miles Davis", "Kind of Blue (Legacy Edition)", 9, art), ("No Art Band", "No Art", 3, "")));
    var found = CoverArtService.ParseItunes(doc.RootElement);
    Equal(1, found.Count);
    Equal("Miles Davis", found[0].Artist);
    Equal("Kind of Blue (Legacy Edition)", found[0].Album);
    Equal(9, found[0].TrackCount);
    True(found[0].ImageUrl.EndsWith("/1000x1000bb.jpg", StringComparison.Ordinal), found[0].ImageUrl);
});
Test("Deezer results are read and entries without artwork are dropped", () =>
{
    var cover = WebAddress.Https("e-cdns-images.dzcdn.net/images/cover/abc/1000x1000-000000-80-0-0.jpg");
    var json = JsonSerializer.Serialize(new
    {
        data = new[]
        {
            new { title = "Kind of Blue", nb_tracks = 9, cover_xl = cover, artist = new { name = "Miles Davis" } },
            new { title = "No Art", nb_tracks = 1, cover_xl = "", artist = new { name = "Someone" } },
        },
    });
    using var doc = JsonDocument.Parse(json);
    var found = CoverArtService.ParseDeezer(doc.RootElement);
    Equal(1, found.Count);
    Equal("Miles Davis", found[0].Artist);
    Equal("Deezer", found[0].Source);
    Equal(cover, found[0].ImageUrl);
});
Test("only covers whose artist and album both match are accepted, best match first", () =>
{
    var candidates = new List<CoverCandidate>
    {
        new("Miles Davis", "Kind of Blue - Live", 12, "live", "iTunes"),
        new("Miles Davis", "Kind of Blue (Legacy Edition)", 9, "legacy", "iTunes"),
        new("Someone Else", "Kind of Blue", 9, "other-artist", "iTunes"),
        new("Miles Davis", "Sketches of Spain", 6, "other-album", "iTunes"),
    };
    var ranked = CoverArtService.Rank(candidates, "Miles Davis", "Kind of Blue", 9);
    Equal(2, ranked.Count);
    Equal("legacy", ranked[0].ImageUrl);
    Equal("live", ranked[1].ImageUrl);
});
Test("a short album name does not match a much longer one that merely contains it", () =>
{
    var candidates = new List<CoverCandidate> { new("Artist", "Live at Wembley Stadium 1986", 20, "x", "iTunes") };
    Equal(0, CoverArtService.Rank(candidates, "Artist", "Live", 20).Count);
});
Test("Hebrew artist and album names match, ignoring an English name in brackets", () =>
{
    var candidates = new List<CoverCandidate>
    {
        new("אברהם פריד (Avraham Fried)", "אני מאמין", 10, "hebrew", "Deezer"),
        new("אברהם פריד", "אלבום אחר", 10, "other", "Deezer"),
    };
    var ranked = CoverArtService.Rank(candidates, "אברהם פריד", "אני מאמין", 10);
    Equal(1, ranked.Count);
    Equal("hebrew", ranked[0].ImageUrl);
});
Test("names are compared without case, punctuation or bracketed edition text", () =>
{
    Equal("kindofblue", CoverArtService.Normalize("Kind of Blue (Legacy Edition)"));
    Equal("simonandgarfunkel", CoverArtService.Normalize("Simon & Garfunkel"));
    Equal("simonandgarfunkel", CoverArtService.Normalize("SIMON AND GARFUNKEL"));
    Equal("deluxe", CoverArtService.Normalize("(Deluxe)"));
});
Test("only the catalogues' own secure image servers are downloaded from", () =>
{
    True(CoverArtService.IsAllowedImageHost(WebAddress.Https("is1-ssl.mzstatic.com/image/a.jpg")), "mzstatic should be allowed");
    True(CoverArtService.IsAllowedImageHost(WebAddress.Https("e-cdns-images.dzcdn.net/a.jpg")), "dzcdn should be allowed");
    True(!CoverArtService.IsAllowedImageHost(WebAddress.Http("is1-ssl.mzstatic.com/a.jpg")), "plain http was accepted");
    True(!CoverArtService.IsAllowedImageHost(WebAddress.Https("mzstatic.com.evil.example/a.jpg")), "look-alike host was accepted");
    True(!CoverArtService.IsAllowedImageHost(WebAddress.Https("example.com/a.jpg")), "unknown host was accepted");
    True(!CoverArtService.IsAllowedImageHost("not a url"), "garbage was accepted");
});
Test("only real JPEG and PNG images are accepted as covers", () =>
{
    Equal(".jpg", CoverArtService.ImageExtension(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00 }));
    Equal(".png", CoverArtService.ImageExtension(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
    Equal(null, CoverArtService.ImageExtension(Encoding.ASCII.GetBytes("<html>sorry</html>")));
    Equal(null, CoverArtService.ImageExtension(new byte[] { 0xFF, 0xD8 }));
});
Test("a cover that was already downloaded is reused without asking the internet", () =>
{
    var folder = TempDir();
    var bytes = new byte[6000];
    bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF;
    var saved = Path.Combine(folder, CoverArtService.CacheKey("Miles Davis", "Kind of Blue") + ".jpg");
    File.WriteAllBytes(saved, bytes);
    var found = new CoverArtService().FindAsync("  miles davis ", "KIND OF BLUE (Deluxe)", 9, folder, CancellationToken.None).GetAwaiter().GetResult();
    Equal(saved, found);
    Equal(null, new CoverArtService().FindAsync("", "Album", 1, folder, CancellationToken.None).GetAwaiter().GetResult());
    Equal(null, new CoverArtService().FindAsync("Artist", "   ", 1, folder, CancellationToken.None).GetAwaiter().GetResult());
});

// ---- AccurateRip & offset detection ----
Test("AccurateRip disc IDs", () =>
{
    var (id1, id2, _) = AccurateRipService.ComputeDiscIds(twoTrackDisc);
    Equal(45000u, id1);
    Equal(120001u, id2);
});
string WriteSamples(params uint[] samples)
{
    var path = Path.Combine(TempDir(), "track.wav");
    using var stream = File.Create(path);
    stream.Write(new byte[WaveFile.HeaderBytes]);
    foreach (var sample in samples) stream.Write(BitConverter.GetBytes(sample));
    return path;
}
Test("AccurateRip CRC weights samples by position", () =>
{
    var (v1, v2) = AccurateRipService.ComputeTrackCrc(WriteSamples(1, 2, 3), false, false);
    Equal(14u, v1);
    Equal(14u, v2);
});
Test("AccurateRip CRC skips the first and last five sectors of the disc", () =>
    Equal(0u, AccurateRipService.ComputeTrackCrc(WriteSamples(1, 2, 3), true, true).V1));
Test("AccurateRip database blocks are parsed", () =>
{
    var data = new List<byte> { 2 };
    data.AddRange(new byte[12]);
    data.Add(5); data.AddRange(BitConverter.GetBytes(0x11223344u)); data.AddRange(new byte[4]);
    data.Add(7); data.AddRange(BitConverter.GetBytes(0xAABBCCDDu)); data.AddRange(new byte[4]);
    var pressings = AccurateRipService.Parse(data.ToArray(), 2);
    Equal(1, pressings.Count);
    Equal(0x11223344u, pressings[0].Crc[0]);
    Equal(7, pressings[0].Confidence[1]);
});
Test("offset detection finds the shift that matches AccurateRip", () =>
{
    var random = new Random(42);
    const int margin = 3528, length = 20000, trueOffset = 667;
    var samples = new uint[length + 2 * margin];
    for (var i = 0; i < samples.Length; i++) samples[i] = (uint)random.Next();
    uint expected = 0;
    unchecked { for (var k = 0; k < length; k++) expected += samples[margin + trueOffset + k] * (uint)(k + 1); }
    var found = DriveOffsetDetector.FindOffset(samples, margin, length, 3000, [(12345u, 3), (expected, 9)]);
    True(found is not null, "no offset found");
    Equal(trueOffset, found!.Value.Offset);
    Equal(9, found.Value.Confidence);
});
Test("offset detection handles negative offsets", () =>
{
    var random = new Random(7);
    const int margin = 3528, length = 5000, trueOffset = -1164;
    var samples = new uint[length + 2 * margin];
    for (var i = 0; i < samples.Length; i++) samples[i] = (uint)random.Next();
    uint expected = 0;
    unchecked { for (var k = 0; k < length; k++) expected += samples[margin + trueOffset + k] * (uint)(k + 1); }
    Equal(trueOffset, DriveOffsetDetector.FindOffset(samples, margin, length, 3000, [(expected, 1)])!.Value.Offset);
});
Test("offset detection reports no match for unrelated audio", () =>
{
    var samples = new uint[10000 + 2 * 3528];
    for (var i = 0; i < samples.Length; i++) samples[i] = (uint)(i * 2654435761u);
    True(DriveOffsetDetector.FindOffset(samples, 3528, 10000, 3000, [(0xDEADBEEFu, 5)]) is null, "false match");
});
Test("per-track verification text", () =>
{
    var ar = new AccurateRipResult(true, [new AccurateRipTrackResult(1, 1, 1, 12, true), new AccurateRipTrackResult(2, 2, 2, 0, false)], "");
    var stats = new RipStats();
    stats.SuspectSectorsByTrack[2] = 3;
    var map = RipPipeline.BuildTrackVerification(twoTrackDisc, ar, stats, secureMode: true);
    Equal("\u2713 AccurateRip (12) \u00b7 Secure read OK", map[1]);
    Equal("\u2717 No AccurateRip match \u00b7 \u26a0 3 suspect sectors", map[2]);
});
Test("silence detection", () =>
{
    True(WaveFile.IsSilent(WriteSamples(0, 0, 0x00050005)), "near-silence not detected");
    True(!WaveFile.IsSilent(WriteSamples(0, 0x10001000)), "audio treated as silence");
});

// ---- MusicBrainz parsing ----
Test("MusicBrainz release is mapped and the matching medium chosen", () =>
{
    var json = """
    {"releases":[{"id":"rel-1","title":"Kind of Blue","date":"1959","barcode":"074646093522",
      "artist-credit":[{"name":"Miles Davis","joinphrase":""}],
      "label-info":[{"catalog-number":"CL 1355","label":{"name":"Columbia"}}],
      "media":[{"discs":[{"id":"DISCID"}],"tracks":[
        {"position":1,"title":"So What","artist-credit":[{"name":"Miles Davis","joinphrase":""}]},
        {"position":2,"title":"Freddie Freeloader","artist-credit":[{"name":"Miles Davis","joinphrase":""}]}]}]}]}
    """;
    using var doc = JsonDocument.Parse(json);
    var disc = new DiscInfo { MusicBrainzDiscId = "DISCID", Tracks = twoTrackDisc.Tracks };
    var best = MusicBrainzService.PickBest(doc.RootElement.GetProperty("releases").EnumerateArray().ToList(), disc, null);
    True(best is not null, "no match");
    var album = MusicBrainzService.Map(best!.Value.Release, best.Value.Medium);
    Equal("Miles Davis", album.Artist);
    Equal("Columbia", album.Label);
    Equal("CL 1355", album.CatalogNumber);
    Equal("Freddie Freeloader", album.Tracks[1].Title);
});
Test("releases with the wrong track count are rejected", () =>
{
    using var doc = JsonDocument.Parse("""[{"id":"x","title":"T","media":[{"tracks":[{"title":"Only one"}]}]}]""");
    True(MusicBrainzService.PickBest(doc.RootElement.EnumerateArray().ToList(), twoTrackDisc, null) is null, "should not match");
});

// ---- Encoding, logs & export ----
Test("FLAC arguments carry tags and cover", () =>
{
    var album = new AlbumMetadata { Artist = "A", Album = "B", ReleaseId = "rel" };
    var args = EncoderService.FlacArgs(album, new TrackMetadata { Number = 1, Title = "T" }, 9, "c.jpg", "in.wav", "out.flac");
    True(args.Contains("--verify") && args.Contains("--tag=TITLE=T") && args.Contains("--tag=MUSICBRAINZ_ALBUMID=rel") && args.Contains("--picture=c.jpg"), string.Join(' ', args));
});
Test("MP3 needs no extra encoder: the built-in one is used unless lame.exe is chosen", () =>
{
    True(EncoderService.ResolveEncoder(OutputFormats.Mp3, new AppSettings()) is null, "the built-in encoder should be used");
    Throws<FileNotFoundException>(() => EncoderService.ResolveEncoder(OutputFormats.Opus, new AppSettings()));
});
Test("the built-in MP3 encoder writes a tagged MP3 file", () =>
{
    var dir = TempDir();
    var wav = Path.Combine(dir, "tone.wav");
    const int frames = 44100;
    using (var stream = File.Create(wav))
    {
        WaveFile.WriteHeader(stream, frames * 4);
        var pcm = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            var value = (short)(Math.Sin(i * 2 * Math.PI * 440 / 44100) * 8000);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4, 2), value);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + 2, 2), value);
        }
        stream.Write(pcm);
    }
    var album = new AlbumMetadata { Artist = "Artist", Album = "Album", Date = "1999" };
    var files = new EncoderService().EncodeAsync([wav], album, dir, new AppSettings { OutputFormat = OutputFormats.Mp3 }, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal(".mp3", Path.GetExtension(files[0]));
    var bytes = File.ReadAllBytes(files[0]);
    True(bytes.Length > 4000, $"the MP3 is only {bytes.Length} bytes");
    Equal("ID3", Encoding.ASCII.GetString(bytes, 0, 3));
});
Test("WAV output copies tracks with template names", () =>
{
    var dir = TempDir();
    var wav = WriteSamples(1, 2, 3, 4);
    var album = new AlbumMetadata { Artist = "A", Album = "B", Tracks = new([new TrackMetadata { Number = 1, Title = "First" }]) };
    var files = new EncoderService().EncodeAsync([wav], album, dir, new AppSettings { OutputFormat = OutputFormats.Wav }, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal("01 - First.wav", Path.GetFileName(files[0]));
});
Test("a damaged track gets its recovered percentage in the file name", () =>
{
    var dir = TempDir();
    var wav = WriteSamples(1, 2, 3, 4);
    var album = new AlbumMetadata { Artist = "A", Album = "B", Tracks = new([new TrackMetadata { Number = 1, Title = "First" }]) };
    var notes = new Dictionary<int, string> { [1] = "(87% recovered)" };
    var files = new EncoderService().EncodeAsync([wav], album, dir, new AppSettings { OutputFormat = OutputFormats.Wav }, null, CancellationToken.None, notes).GetAwaiter().GetResult();
    Equal("01 - First (87% recovered).wav", Path.GetFileName(files[0]));
});
Test("cue sheet puts the hidden track in track 1's pregap", () =>
{
    var dir = TempDir();
    var album = new AlbumMetadata { Artist = "A", Album = "B", Tracks = new([new TrackMetadata { Number = 1, Title = "One" }, new TrackMetadata { Number = 2, Title = "Two" }]) };
    var cue = File.ReadAllText(RipLogWriter.WriteCue(dir, album, ["01 - One.flac", "02 - Two.flac"], "00 - Hidden Track.flac"));
    var hidden = cue.IndexOf("00 - Hidden Track.flac", StringComparison.Ordinal);
    var index00 = cue.IndexOf("INDEX 00 00:00:00", StringComparison.Ordinal);
    var first = cue.IndexOf("01 - One.flac", StringComparison.Ordinal);
    True(hidden > 0 && hidden < index00 && index00 < first, cue);
    Equal(2, cue.Split("TRACK ").Length - 1);
});
Test("export copies, verifies and publishes atomically to a folder destination", () =>
{
    var source = TempDir();
    File.WriteAllText(Path.Combine(source, "01 - Song.flac"), "audio");
    Directory.CreateDirectory(Path.Combine(source, ".raw"));
    File.WriteAllText(Path.Combine(source, ".raw", "01.wav"), "raw");
    var library = TempDir();
    var settings = new AppSettings { DestinationKind = DestinationKinds.Folder, DestinationFolder = library };
    var album = new AlbumMetadata { Artist = "Artist", Album = "Album" };
    var final = new ExportService().ExportAsync(source, album, settings, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal(Path.Combine(library, "Artist", "Album"), final);
    True(File.Exists(Path.Combine(final!, "01 - Song.flac")), "track not copied");
    True(!Directory.Exists(Path.Combine(final!, ".raw")), "temporary files copied");
    True(!Directory.EnumerateDirectories(Path.Combine(library, "Artist"), ".partial-*").Any(), "partial folder left behind");
    var second = new ExportService().ExportAsync(source, album, settings, null, CancellationToken.None).GetAwaiter().GetResult();
    Equal(Path.Combine(library, "Artist", "Album (2)"), second);
});
Test("update check compares versions", () =>
{
    using var doc = JsonDocument.Parse("""{"tag_name":"v2.2.0","html_url":"u"}""");
    True(UpdateChecker.Parse(doc.RootElement, new Version(2, 1, 0)) is { Latest.Minor: 2 }, "newer not detected");
    True(UpdateChecker.Parse(doc.RootElement, new Version(2, 2, 0)) is null, "same version flagged");
});

Console.WriteLine();
if (failures.Count > 0)
{
    Console.Error.WriteLine($"{failures.Count} of {failures.Count + passed} self-tests failed.");
    return 1;
}
Console.WriteLine($"All {passed} CD Ripper self-tests passed.");
return 0;
