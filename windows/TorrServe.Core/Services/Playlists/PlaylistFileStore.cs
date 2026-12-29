using System;
using System.IO;
using System.Text;

namespace TorrServe.Core.Services.Playlists;

/// <summary>
/// PM-063: writes and prunes generated playlists. Every file this app writes
/// is named <c>{uuid}.m3u8</c>; the pruner only ever deletes files matching
/// that exact shape, so unrelated user files in the same folder are safe.
/// </summary>
public static class PlaylistFileStore
{
    public const string Extension = ".m3u8";
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);

    /// <summary>True only for file names this app creates: UUID stem + .m3u8.</summary>
    public static bool IsOwnPlaylistFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        var name = Path.GetFileName(fileName);
        if (!name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return false;
        var stem = name[..^Extension.Length];
        return Guid.TryParseExact(stem, "D", out _) || Guid.TryParseExact(stem, "N", out _);
    }

    public static string NewFileName() => Guid.NewGuid().ToString("D") + Extension;

    /// <summary>
    /// Writes <paramref name="content"/> as UTF-8 (no BOM) to a fresh UUID
    /// .m3u8 file, staging through a sibling temp file and moving it into
    /// place so a reader never observes a half-written playlist.
    /// </summary>
    public static string WriteAtomic(string directory, string content)
    {
        if (string.IsNullOrEmpty(directory)) throw new ArgumentException("Directory is required.", nameof(directory));
        Directory.CreateDirectory(directory);
        var fileName = NewFileName();
        var finalPath = Path.Combine(directory, fileName);
        var tempPath = Path.Combine(directory, "." + fileName + ".tmp");
        try
        {
            File.WriteAllText(tempPath, content ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, finalPath, overwrite: false);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { }
            throw;
        }
        return finalPath;
    }

    /// <summary>
    /// Deletes only own UUID .m3u8 files whose last write is strictly older
    /// than <paramref name="maxAge"/> (default 7 days). Returns the count
    /// removed. Missing directories are a no-op.
    /// </summary>
    public static int Prune(string directory, DateTime utcNow, TimeSpan? maxAge = null)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return 0;
        var cutoff = utcNow - (maxAge ?? DefaultMaxAge);
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (!IsOwnPlaylistFileName(Path.GetFileName(path))) continue;
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(path); }
            catch { continue; }
            if (written >= cutoff) continue;
            try
            {
                File.Delete(path);
                removed++;
            }
            catch { }
        }
        return removed;
    }
}
