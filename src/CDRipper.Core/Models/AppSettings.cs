using System.Text.Json.Serialization;
using CDRipper.Services;

namespace CDRipper.Models;

public static class OutputFormats
{
    public const string Flac = "FLAC";
    public const string Mp3 = "MP3";
    public const string Opus = "Opus";
    public const string Wav = "WAV";
    public static IReadOnlyList<string> All { get; } = [Flac, Mp3, Opus, Wav];
}

public static class DestinationKinds
{
    public const string None = "None";
    /// <summary>Any folder: local disk, USB drive or an SMB share such as \\server\music.</summary>
    public const string Folder = "Folder";
    public const string Nfs = "NFS";
    public static IReadOnlyList<string> All { get; } = [None, Folder, Nfs];
}

public sealed class AppSettings
{
    public const int CurrentVersion = 4;

    /// <summary>0 for files written by 1.x; used for one-time migration.</summary>
    public int SettingsVersion { get; set; }

    // AI
    public string AiProvider { get; set; } = "OpenAI";
    /// <summary>Blank means "use the selected provider's default address".</summary>
    public string AiBaseUrl { get; set; } = "";
    public string AiModel { get; set; } = "gpt-4.1-mini";
    public int AiTimeoutSeconds { get; set; } = 90;
    public string ProtectedApiKey { get; set; } = "";
    [JsonIgnore] public string ApiKey { get; set; } = "";

    // Metadata
    public string MusicBrainzBaseUrl { get; set; } = WebAddress.Https("musicbrainz.org");
    public string CoverArtBaseUrl { get; set; } = WebAddress.Https("coverartarchive.org");
    public string ContactEmail { get; set; } = "";

    // Ripping
    public string LocalStagingFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "CD Ripper");
    public bool KeepLocalCopy { get; set; } = true;
    /// <summary>MP3 by default: small files that play everywhere. The MP3 encoder is built in.</summary>
    public string OutputFormat { get; set; } = OutputFormats.Mp3;
    /// <summary>MP3 quality in kbit/s (constant bitrate, 96 to 320).</summary>
    public int Mp3BitRate { get; set; } = 192;
    /// <summary>Optional: a lame.exe to use instead of the built-in MP3 encoder.</summary>
    public string Mp3EncoderPath { get; set; } = "";
    public string OpusEncoderPath { get; set; } = "";
    /// <summary>Read every track twice and compare. Off by default: it doubles the time, and for MP3 it is rarely worth it.</summary>
    public bool SecureMode { get; set; }
    /// <summary>Drive read offset correction in samples (see the AccurateRip drive offset list).</summary>
    public int DriveReadOffset { get; set; }
    /// <summary>Drive model the read offset was set for; used to warn when a different drive is used.</summary>
    public string OffsetDriveModel { get; set; } = "";
    public bool VerifyAccurateRip { get; set; } = true;
    /// <summary>Trust the drive's C2 error pointers in secure mode: read once when C2 reports no errors (faster).</summary>
    public bool UseC2 { get; set; }
    /// <summary>Rip hidden track one audio (audio hidden before track 1) as track 00 when present.</summary>
    public bool RipHiddenTrack { get; set; } = true;
    /// <summary>Eject after each rip and automatically rip the next disc when it is matched on MusicBrainz.</summary>
    public bool BatchMode { get; set; }
    public string FileNameTemplate { get; set; } = FileNamer.DefaultTemplate;

    // Destination
    public string DestinationKind { get; set; } = DestinationKinds.None;
    public string DestinationFolder { get; set; } = "";
    public string NfsServer { get; set; } = "";
    public string NfsExport { get; set; } = "";
    public string NfsMountPoint { get; set; } = @"Z:\";
    public string NfsMountOptions { get; set; } = "anon";
    public bool AutoMountNfs { get; set; }

    // App
    public bool CheckForUpdates { get; set; } = true;
}
