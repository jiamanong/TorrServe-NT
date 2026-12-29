using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.AppUpdates;

namespace TorrServe.Windows.Services.AppUpdates;

/// <summary>
/// Validates and extracts a release ZIP into a clean staging payload folder.
/// Rejects entries outside the package root, traversal, duplicate paths,
/// symlinks, forbidden files, oversized archives and missing required files.
/// Nothing is executed from the archive during this step.
/// </summary>
internal static class AppUpdateArchiveExtractor
{
    public static async Task ExtractValidatedAsync(
        string zipPath,
        string payloadDirectory,
        AppSemanticVersion version,
        CancellationToken cancellationToken = default)
    {
        var prefix = AppUpdateArchivePolicy.PackageName(version) + "/";
        var payloadRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payloadDirectory));
        Directory.CreateDirectory(payloadRoot);
        var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalExpanded = 0;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullName = entry.FullName;
                if (string.IsNullOrEmpty(fullName) || fullName.Contains('\\') || fullName.Contains(':') || fullName.Contains('\0'))
                    throw InvalidArchive("archive entry has an invalid name");
                if (!fullName.StartsWith(prefix, StringComparison.Ordinal))
                    throw InvalidArchive("archive entry is outside the package root");
                if (fullName == prefix) continue;
                var relative = fullName[prefix.Length..];
                var isDirectory = relative.EndsWith('/');
                if (isDirectory) relative = relative.TrimEnd('/');
                var segments = relative.Split('/');
                if (segments.Length == 0 || segments.Any(segment => segment.Length == 0 || segment == "." || segment == ".."))
                    throw InvalidArchive("archive entry has an invalid path");
                if (relative.StartsWith("publish/", StringComparison.OrdinalIgnoreCase) || string.Equals(relative, "publish", StringComparison.OrdinalIgnoreCase))
                    throw InvalidArchive("archive contains a publish directory entry");
                if (isDirectory) continue;

                if (IsSymlink(entry))
                    throw InvalidArchive("archive contains a symbolic link");
                var leaf = segments[^1];
                var extension = Path.GetExtension(leaf);
                if (AppUpdateArchivePolicy.ForbiddenExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                    throw InvalidArchive($"archive contains a forbidden file: {leaf}");
                if (leaf.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
                    throw InvalidArchive("archive contains an environment file");
                if (!extracted.Add(relative))
                    throw InvalidArchive($"archive contains a duplicate entry: {relative}");

                var length = entry.Length;
                if (length < 0 || length > AppUpdateArchivePolicy.MaxExpandedBytes
                    || totalExpanded > AppUpdateArchivePolicy.MaxExpandedBytes - length)
                    throw InvalidArchive("archive expands beyond the allowed size");
                totalExpanded += length;

                var normalizedRelative = relative.Replace('/', Path.DirectorySeparatorChar);
                var target = Path.GetFullPath(Path.Combine(payloadRoot, normalizedRelative));
                if (!target.StartsWith(payloadRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw InvalidArchive("archive entry escapes the staging directory");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = entry.Open();
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long written = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > length) throw InvalidArchive($"archive entry exceeds its declared size: {relative}");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (written != length) throw InvalidArchive($"archive entry is truncated: {relative}");
            }
        }
        catch (InvalidDataException ex)
        {
            throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The update archive is corrupt.", ex);
        }
        catch (IOException ex)
        {
            throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The update archive could not be extracted.", ex);
        }

        if (extracted.Count == 0)
            throw InvalidArchive("archive is empty");
        foreach (var required in AppUpdateArchivePolicy.RequiredFiles)
        {
            var normalized = required.Replace('\\', '/');
            if (!extracted.Contains(normalized))
                throw InvalidArchive($"archive is missing required file: {required}");
        }
    }

    private static bool IsSymlink(ZipArchiveEntry entry)
    {
        // Unix file type bits in the high 16 bits; S_IFLNK = 0xA000.
        var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
        return (unixMode & 0xF000) == 0xA000;
    }

    private static AppUpdateException InvalidArchive(string reason)
        => new(AppUpdateErrorKind.InvalidArchive, $"The update archive failed validation: {reason}.");
}
