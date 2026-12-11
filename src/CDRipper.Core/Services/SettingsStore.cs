using System.Text.Json;
using CDRipper.Models;

namespace CDRipper.Services;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public SettingsStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CD Ripper", "settings.json");
    }

    public string FilePath { get; }

    /// <summary>Set when Load() had to recover from a problem. The UI should show this to the user.</summary>
    public string? LoadWarning { get; private set; }

    public AppSettings Load()
    {
        LoadWarning = null;
        if (!File.Exists(FilePath)) return new AppSettings { SettingsVersion = AppSettings.CurrentVersion };

        AppSettings settings;
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var backup = BackupCorruptFile();
            LoadWarning = backup is null
                ? "Your settings file could not be read, so defaults were loaded."
                : $"Your settings file could not be read, so defaults were loaded. The old file was saved as {Path.GetFileName(backup)}.";
            return new AppSettings { SettingsVersion = AppSettings.CurrentVersion };
        }

        Migrate(settings);

        try
        {
            settings.ApiKey = DpapiService.Unprotect(settings.ProtectedApiKey);
        }
        catch (Exception)
        {
            settings.ApiKey = "";
            LoadWarning = "Your saved AI API key could not be decrypted on this Windows account. Please enter it again in Settings.";
        }

        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        settings.SettingsVersion = AppSettings.CurrentVersion;
        settings.ProtectedApiKey = DpapiService.Protect(settings.ApiKey);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, FilePath, overwrite: true);
    }

    internal static void Migrate(AppSettings settings)
    {
        if (settings.SettingsVersion >= AppSettings.CurrentVersion) return;
        // 1.x only knew NFS; keep exporting there if it was configured.
        if (settings.SettingsVersion < 2 && !string.IsNullOrWhiteSpace(settings.NfsServer) && settings.DestinationKind == DestinationKinds.None)
            settings.DestinationKind = DestinationKinds.Nfs;
        // Version 4: discs are converted to MP3 and ripped in one quick pass. This is applied once; the choices
        // can be changed again in Settings and will then be kept.
        if (settings.SettingsVersion < 4)
        {
            settings.OutputFormat = OutputFormats.Mp3;
            settings.SecureMode = false;
        }
        if (!OutputFormats.All.Contains(settings.OutputFormat, StringComparer.OrdinalIgnoreCase))
            settings.OutputFormat = OutputFormats.Mp3;
        if (string.IsNullOrWhiteSpace(settings.FileNameTemplate)) settings.FileNameTemplate = FileNamer.DefaultTemplate;
        settings.SettingsVersion = AppSettings.CurrentVersion;
    }

    private string? BackupCorruptFile()
    {
        try
        {
            var backup = Path.Combine(Path.GetDirectoryName(FilePath)!, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(FilePath, backup, overwrite: false);
            return backup;
        }
        catch
        {
            return null;
        }
    }
}
