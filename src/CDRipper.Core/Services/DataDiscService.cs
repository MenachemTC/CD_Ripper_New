namespace CDRipper.Services;

/// <summary>One music file found on a data disc (for example an MP3 disc).</summary>
public sealed record DataDiscFile(string FullPath, string RelativePath, long Length);

/// <summary>The music files found on a data disc, plus the disc's own name.</summary>
public sealed record DataDiscContents(string Root, string Label, IReadOnlyList<DataDiscFile> Files)
{
    public long TotalBytes => Files.Sum(f => f.Length);
}

/// <summary>
/// Finds music files on discs that are not audio CDs (MP3 discs and similar) so they can simply be copied
/// to the library without ripping or re-encoding.
/// </summary>
public static class DataDiscService
{
    private const string DataDiscMessage = "This is a data disc";

    public static readonly string[] MusicExtensions = [".mp3", ".m4a", ".aac", ".wma", ".flac", ".wav", ".ogg", ".opus", ".aif", ".aiff"];

    /// <summary>True when reading the table of contents failed only because the disc is a data disc rather than an audio CD.</summary>
    public static bool IsDataDiscError(Exception ex) =>
        ex is InvalidDataException && ex.Message.StartsWith(DataDiscMessage, StringComparison.Ordinal);

    /// <summary>Looks for music files on the disc in the given drive (for example "E:"). Returns null when there are none.</summary>
    public static DataDiscContents? Scan(string drive, CancellationToken ct)
    {
        var text = drive.Trim();
        if (text.Length < 2 || text[1] != ':') throw new ArgumentException("Choose a valid disc drive.", nameof(drive));
        var root = char.ToUpperInvariant(text[0]) + ":" + Path.DirectorySeparatorChar;
        if (!Directory.Exists(root)) return null;
        var files = ScanFolder(root, ct);
        return files.Count == 0 ? null : new DataDiscContents(root, VolumeLabel(root), files);
    }

    /// <summary>Finds music files in a folder tree, sorted by path. Everything else on the disc is ignored.</summary>
    public static IReadOnlyList<DataDiscFile> ScanFolder(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        var found = new List<DataDiscFile>();
        foreach (var path in Directory.EnumerateFiles(root, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (!MusicExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
            long length = 0;
            try { length = new FileInfo(path).Length; }
            catch (IOException) { }
            found.Add(new DataDiscFile(path, Path.GetRelativePath(root, path), length));
        }
        return found.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string VolumeLabel(string root)
    {
        try { return new DriveInfo(root).VolumeLabel.Trim(); }
        catch (Exception) { return ""; }
    }
}
