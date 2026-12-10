using System.Security.Cryptography;
using CDRipper.Models;

namespace CDRipper.Services;

/// <summary>
/// Copies a finished album to the configured destination (any folder, an SMB share, or an NFS export).
/// Files go to a hidden ".partial" folder first, are verified, then the folder is renamed in one step,
/// so a failed copy never leaves a half-finished album in the library.
/// </summary>
public sealed class ExportService
{
    public async Task<string?> ExportAsync(string albumFolder, AlbumMetadata album, AppSettings settings, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        if (settings.DestinationKind == DestinationKinds.None) return null;
        var root = await EnsureAvailableAsync(settings, ct);
        return await Task.Run(() => Copy(albumFolder, album, root, progress, ct), ct);
    }

    /// <summary>
    /// Copies music files straight from a data disc (such as an MP3 disc) into the library, keeping their folders.
    /// When no library destination is set, the files go to the local music folder instead.
    /// </summary>
    public async Task<string> ExportFilesAsync(IReadOnlyList<DataDiscFile> files, AlbumMetadata album, AppSettings settings, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        if (files.Count == 0) throw new InvalidOperationException("There are no songs to copy.");
        string root;
        if (settings.DestinationKind == DestinationKinds.None)
        {
            if (string.IsNullOrWhiteSpace(settings.LocalStagingFolder))
                throw new InvalidOperationException("Choose a folder for your music in Settings.");
            root = settings.LocalStagingFolder.Trim();
            Directory.CreateDirectory(root);
        }
        else
        {
            root = await EnsureAvailableAsync(settings, ct);
        }
        var list = files.Select(f => (Source: f.FullPath, Relative: f.RelativePath)).ToList();
        return await Task.Run(() => CopyFiles(list, album, root, progress, ct), ct);
    }

    public async Task<string> EnsureAvailableAsync(AppSettings settings, CancellationToken ct)
    {
        var root = ResolveRoot(settings);
        if (settings.DestinationKind == DestinationKinds.Nfs && settings.AutoMountNfs && !Directory.Exists(root))
            await MountNfsAsync(settings, ct);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException(settings.DestinationKind == DestinationKinds.Nfs
                ? $"The NFS share is not mounted at {root}. Turn on automatic mounting or mount it manually."
                : $"The destination folder {root} is not available. Check that the drive or network share is connected.");

        var probe = Path.Combine(root, $".cdripper-write-test-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(probe, "ok", ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException($"CD Ripper cannot write to {root}. Check the share's permissions.", ex);
        }
        finally
        {
            try { File.Delete(probe); } catch { }
        }
        return root;
    }

    internal static string ResolveRoot(AppSettings settings) => settings.DestinationKind switch
    {
        DestinationKinds.Folder when !string.IsNullOrWhiteSpace(settings.DestinationFolder) => settings.DestinationFolder.Trim(),
        DestinationKinds.Folder => throw new InvalidOperationException("Choose a destination folder in Settings."),
        DestinationKinds.Nfs when !string.IsNullOrWhiteSpace(settings.NfsMountPoint) => settings.NfsMountPoint.Trim(),
        DestinationKinds.Nfs => throw new InvalidOperationException("Enter the NFS mount point (for example Z:\\) in Settings."),
        _ => throw new InvalidOperationException("No destination is configured."),
    };

    private static async Task MountNfsAsync(AppSettings settings, CancellationToken ct)
    {
        var mount = Path.Combine(Environment.SystemDirectory, "mount.exe");
        if (!File.Exists(mount))
            throw new FileNotFoundException("Automatic NFS mounting needs the Windows \"Client for NFS\" feature. Turn it on in Windows Features, or mount the share yourself.");
        if (string.IsNullOrWhiteSpace(settings.NfsServer) || string.IsNullOrWhiteSpace(settings.NfsExport))
            throw new InvalidOperationException("Enter the NFS server and export path in Settings.");
        var share = $@"\\{settings.NfsServer.Trim()}\{settings.NfsExport.Trim().Trim('/').Replace('/', '\\')}";
        var drive = settings.NfsMountPoint.Trim().TrimEnd('\\');
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.NfsMountOptions)) { args.Add("-o"); args.Add(settings.NfsMountOptions.Trim()); }
        args.Add(share);
        args.Add(drive);
        await ProcessRunner.RunAsync(mount, args, "NFS mount", ct);
    }

    internal static string Copy(string albumFolder, AlbumMetadata album, string root, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        var files = Directory.EnumerateFiles(albumFolder, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(albumFolder, f).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.')))
            .Select(f => (Source: f, Relative: Path.GetRelativePath(albumFolder, f)))
            .ToList();
        return CopyFiles(files, album, root, progress, ct);
    }

    internal static string CopyFiles(IReadOnlyList<(string Source, string Relative)> files, AlbumMetadata album, string root, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        var artistDir = Path.Combine(root, PathSafety.Segment(album.Artist, "Unknown Artist"));
        Directory.CreateDirectory(artistDir);
        var albumName = PathSafety.Segment(album.Album, "Unknown Album");
        var temp = Path.Combine(artistDir, $".partial-{Guid.NewGuid().ToString("N")[..8]}-{albumName}");
        try
        {
            Directory.CreateDirectory(temp);
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var relative = files[i].Relative;
                var target = Path.Combine(temp, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyVerified(files[i].Source, target);
                progress?.Report(new RipProgress(i + 1, files.Count, 100, $"Copied {relative}"));
            }

            var final = Path.Combine(artistDir, albumName);
            for (var n = 2; Directory.Exists(final); n++) final = Path.Combine(artistDir, $"{albumName} ({n})");
            Directory.Move(temp, final);
            return final;
        }
        catch
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            throw;
        }
    }

    private static void CopyVerified(string source, string target)
    {
        byte[] sourceHash;
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[1 << 20];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
            }
            output.Flush(true);
            sourceHash = hasher.GetHashAndReset();
        }

        byte[] targetHash;
        using (var check = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            targetHash = SHA256.HashData(check);
        if (!sourceHash.AsSpan().SequenceEqual(targetHash))
            throw new IOException($"Verification failed for {Path.GetFileName(target)}: the copy does not match the original.");
    }
}
