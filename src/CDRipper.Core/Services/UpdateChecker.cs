using System.Net;
using System.Text.Json;

namespace CDRipper.Services;

public sealed record UpdateInfo(Version Latest, string Url);

/// <summary>Checks the CD Ripper GitHub Releases feed for a newer version. Sends no personal data.</summary>
public static class UpdateChecker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private const string LatestRelease = "api.github.com/repos/MenachemTC/CD_Ripper_New/releases/latest";
    private const string InstallerAsset = "CD-Ripper-Setup.exe";

    public static Version CurrentVersion => typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0);

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, WebAddress.Https(LatestRelease));
            request.Headers.UserAgent.ParseAdd("CDRipper-UpdateCheck");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound || !response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return Parse(document.RootElement, CurrentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    internal static UpdateInfo? Parse(JsonElement release, Version current)
    {
        if (!release.TryGetProperty("tag_name", out var tag) || tag.GetString() is not { } text) return null;
        if (!Version.TryParse(text.TrimStart('v', 'V'), out var latest)) return null;
        if (Normalize(latest) <= Normalize(current)) return null;
        var url = release.TryGetProperty("html_url", out var html) ? html.GetString() ?? "" : "";
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out var name) || !string.Equals(name.GetString(), InstallerAsset, StringComparison.OrdinalIgnoreCase)) continue;
                if (asset.TryGetProperty("browser_download_url", out var download) && download.GetString() is { } assetUrl
                    && Uri.TryCreate(assetUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                    && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                    return new UpdateInfo(latest, assetUrl);
            }
        }
        return new UpdateInfo(latest, url);
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
}
