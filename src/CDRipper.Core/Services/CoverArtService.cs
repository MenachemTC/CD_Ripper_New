using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CDRipper.Services;

/// <summary>One possible cover found by a search, before it is checked against the album being looked for.</summary>
internal sealed record CoverCandidate(string Artist, string Album, int TrackCount, string ImageUrl, string Source);

/// <summary>
/// Finds the official album cover by artist and album name when MusicBrainz has no cover for a disc.
/// It searches the iTunes and Deezer catalogues (no account or key needed), keeps only results whose artist and
/// album both match, and downloads the front cover. It never makes up artwork and never throws: a missing cover
/// must not stop a rip.
/// </summary>
public sealed partial class CoverArtService
{
    private const int MinImageBytes = 4096;
    private const int MaxImageBytes = 8 * 1024 * 1024;
    private const int MaxDownloadAttempts = 3;
    private static readonly string[] AllowedImageHosts = ["mzstatic.com", "dzcdn.net"];
    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Bracketed();

    /// <summary>
    /// Returns the path of a saved cover image for the album, or null when none was found.
    /// A cover that was already downloaded for the same artist and album is reused without asking the internet.
    /// </summary>
    public async Task<string?> FindAsync(string artist, string album, int trackCount, string folder, CancellationToken ct)
    {
        artist = artist.Trim();
        album = album.Trim();
        if (artist.Length == 0 || album.Length == 0) return null;
        if (CachedPath(folder, artist, album) is { } cached) return cached;

        var searches = new Func<Task<List<CoverCandidate>>>[]
        {
            () => SearchItunesAsync(artist, album, ct),
            () => SearchDeezerAsync(artist, album, ct),
        };
        foreach (var search in searches)
        {
            List<CoverCandidate> found;
            try { found = await search(); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or TaskCanceledException) { continue; }
            foreach (var candidate in Rank(found, artist, album, trackCount).Take(MaxDownloadAttempts))
                if (await DownloadAsync(candidate, folder, artist, album, ct) is { } saved) return saved;
        }
        return null;
    }

    // ---- Searching -------------------------------------------------------

    private static async Task<List<CoverCandidate>> SearchItunesAsync(string artist, string album, CancellationToken ct)
    {
        var url = WebAddress.Https("itunes.apple.com/search") + "?media=music&entity=album&limit=10&term=" + Uri.EscapeDataString(artist + " " + album);
        using var document = await GetJsonAsync(url, ct);
        return document is null ? [] : ParseItunes(document.RootElement);
    }

    private static async Task<List<CoverCandidate>> SearchDeezerAsync(string artist, string album, CancellationToken ct)
    {
        var baseUrl = WebAddress.Https("api.deezer.com/search/album") + "?limit=10&q=";
        var exact = "artist:\"" + NoQuotes(artist) + "\" album:\"" + NoQuotes(album) + "\"";
        foreach (var query in new[] { exact, artist + " " + album })
        {
            using var document = await GetJsonAsync(baseUrl + Uri.EscapeDataString(query), ct);
            if (document is null) continue;
            var found = ParseDeezer(document.RootElement);
            if (found.Count > 0) return found;
        }
        return [];
    }

    private static async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return null;
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    internal static List<CoverCandidate> ParseItunes(JsonElement root)
    {
        var list = new List<CoverCandidate>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in results.EnumerateArray())
        {
            var art = Str(item, "artworkUrl100");
            if (art.Length == 0) continue;
            // The catalogue returns a 100 pixel thumbnail; the same address with a larger size gives the full cover.
            var large = art.Replace("100x100bb", "1000x1000bb", StringComparison.Ordinal);
            list.Add(new CoverCandidate(Str(item, "artistName"), Str(item, "collectionName"), Int(item, "trackCount"), large, "iTunes"));
        }
        return list;
    }

    internal static List<CoverCandidate> ParseDeezer(JsonElement root)
    {
        var list = new List<CoverCandidate>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in data.EnumerateArray())
        {
            var image = Str(item, "cover_xl");
            if (image.Length == 0) image = Str(item, "cover_big");
            if (image.Length == 0) image = Str(item, "cover_medium");
            if (image.Length == 0) continue;
            var artist = item.TryGetProperty("artist", out var credit) ? Str(credit, "name") : "";
            list.Add(new CoverCandidate(artist, Str(item, "title"), Int(item, "nb_tracks"), image, "Deezer"));
        }
        return list;
    }

    // ---- Choosing the right cover ----------------------------------------

    /// <summary>
    /// Keeps only candidates whose artist AND album both match what was asked for, best match first.
    /// A matching track count is a small bonus. A cover for a different album is never returned.
    /// </summary>
    internal static IReadOnlyList<CoverCandidate> Rank(IEnumerable<CoverCandidate> candidates, string artist, string album, int trackCount)
    {
        var wantedArtist = Normalize(artist);
        var wantedAlbum = Normalize(album);
        return candidates
            .Select(c => (Candidate: c, Score: Score(c, wantedArtist, wantedAlbum, trackCount)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Candidate)
            .ToList();
    }

    private static int Score(CoverCandidate candidate, string wantedArtist, string wantedAlbum, int trackCount)
    {
        var artistMatch = Match(Normalize(candidate.Artist), wantedArtist);
        var albumMatch = Match(Normalize(candidate.Album), wantedAlbum);
        if (artistMatch == 0 || albumMatch == 0) return 0;
        var score = artistMatch + albumMatch;
        if (trackCount > 0 && candidate.TrackCount == trackCount) score += 3;
        return score;
    }

    /// <summary>10 for the same text, 5 when one contains the other and they are of similar length, otherwise 0.</summary>
    private static int Match(string found, string wanted)
    {
        if (found.Length == 0 || wanted.Length == 0) return 0;
        if (found == wanted) return 10;
        var shorter = Math.Min(found.Length, wanted.Length);
        var longer = Math.Max(found.Length, wanted.Length);
        var contained = found.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(found, StringComparison.Ordinal);
        return contained && shorter >= 3 && shorter * 5 >= longer * 2 ? 5 : 0;
    }

    /// <summary>Lower case letters and digits only (any language). Text in brackets such as "(Deluxe Edition)" is ignored.</summary>
    internal static string Normalize(string? text)
    {
        var value = (text ?? "").Replace("&", " and ", StringComparison.Ordinal);
        var plain = LettersOnly(Bracketed().Replace(value, " "));
        return plain.Length > 0 ? plain : LettersOnly(value);
    }

    private static string LettersOnly(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    // ---- Downloading -----------------------------------------------------

    /// <summary>Only the catalogues' own image servers are trusted, and only over a secure connection.</summary>
    internal static bool IsAllowedImageHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host.ToLowerInvariant();
        return AllowedImageHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));
    }

    /// <summary>The file extension for a JPEG or PNG image, or null for anything else (such as a web page).</summary>
    internal static string? ImageExtension(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return ".png";
        return null;
    }

    internal static string CacheKey(string artist, string album)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(artist) + "|" + Normalize(album)));
        return "cover-" + Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    internal static string? CachedPath(string folder, string artist, string album)
    {
        foreach (var extension in new[] { ".jpg", ".png" })
        {
            var path = Path.Combine(folder, CacheKey(artist, album) + extension);
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MinImageBytes) return path;
            }
            catch (IOException) { }
        }
        return null;
    }

    private static async Task<string?> DownloadAsync(CoverCandidate candidate, string folder, string artist, string album, CancellationToken ct)
    {
        if (!IsAllowedImageHost(candidate.ImageUrl)) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, candidate.ImageUrl);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return null;
            if (response.RequestMessage?.RequestUri is { } final && !IsAllowedImageHost(final.AbsoluteUri)) return null;
            if (response.Content.Headers.ContentLength is long length && length > MaxImageBytes) return null;
            var bytes = await ReadLimitedAsync(response.Content, ct);
            if (bytes is null || bytes.Length < MinImageBytes || ImageExtension(bytes) is not { } extension) return null;
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, CacheKey(artist, album) + extension);
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxImageBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // ---- Small helpers ---------------------------------------------------

    private static string UserAgent
    {
        get
        {
            var version = typeof(CoverArtService).Assembly.GetName().Version?.ToString(3) ?? "2.3.0";
            var project = WebAddress.Https("github.com/MenachemTC/CD_Ripper_New");
            return $"CDRipper/{version} ( {project} )";
        }
    }

    private static string NoQuotes(string value) => value.Replace('"', ' ');

    private static string Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim()
            : "";

    private static int Int(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;
}
