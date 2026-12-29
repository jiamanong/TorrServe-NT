using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TorrServe.Windows.Services;

/// <summary>
/// Probes well-known install paths for common Windows video players so the
/// Library picker can show only those actually present, and so a first-run
/// fallback can pick a sane default.
/// <para>
/// W09.4 will move this list to a runtime-detected registry scan;
/// W09.x ships the static probe list.
/// </para>
/// <para>
/// PM-064: <see cref="DetectedPlayer.SupportsPlaylist"/> marks players that
/// can open an M3U/M3U8 playlist. Capability is declared statically from the
/// known executable name - never probed by launching the executable - so an
/// unknown custom player is treated as unsupported (no false positives).
/// </para>
/// </summary>
public static class KnownPlayers
{
    public record struct DetectedPlayer(string DisplayName, string Path, bool SupportsPlaylist = false);

    private static readonly (string DisplayName, string Path, bool SupportsPlaylist)[] ProbePaths =
    {
        ("MPC-BE (64-bit)", @"C:\Program Files\MPC-BE x64\mpc-be64.exe", true),
        ("MPC-BE (32-bit)", @"C:\Program Files\MPC-BE\mpc-be.exe", true),
        ("MPC-HC (64-bit)", @"C:\Program Files\MPC-HC\mpc-hc64.exe", true),
        ("MPC-HC (32-bit)", @"C:\Program Files (x86)\MPC-HC\mpc-hc.exe", true),
        ("VLC",             @"C:\Program Files\VLC\vlc.exe", true),
        ("VLC (32-bit)",    @"C:\Program Files (x86)\VideoLAN\VLC\vlc.exe", true),
        ("PotPlayer 64",    @"C:\Program Files\DAUM\PotPlayer\PotPlayer64.exe", true),
        ("PotPlayer 32",    @"C:\Program Files (x86)\DAUM\PotPlayer\PotPlayer.exe", true),
        ("SMPlayer",        @"C:\Program Files\SMPlayer\smplayer.exe", true),
    };

    // PM-064: executable names (basename only) that are known to open M3U
    // playlists. Shared by the install probes above and the custom-path check.
    private static readonly HashSet<string> PlaylistCapableExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "mpc-be64.exe", "mpc-be.exe",
        "mpc-hc64.exe", "mpc-hc.exe",
        "vlc.exe",
        "potplayer64.exe", "potplayer.exe",
        "smplayer.exe",
    };

    public const string MpcBeFallbackPath = @"C:\Program Files\MPC-BE\mpc-be64.exe";

    public static DetectedPlayer[] DetectInstalled() =>
        ProbePaths.Where(p => File.Exists(p.Path))
                  .Select(p => new DetectedPlayer(p.DisplayName, p.Path, p.SupportsPlaylist))
                  .ToArray();

    public static bool HasMpcBeFallback() => File.Exists(MpcBeFallbackPath);

    // W09.4: the declared fallback path was missing from ProbePaths so a
    // strict equality match always failed. Probe the literal fallback path
    // directly and only return a DetectedPlayer when the file is actually
    // present. Display name is hard-coded so we never surface a wrong
    // "(64-bit)" / "(32-bit)" suffix when the probe list and the fallback
    // path disagree.
    public static DetectedPlayer? DetectMpcBeFallback()
    {
        if (!File.Exists(MpcBeFallbackPath)) return null;
        return new DetectedPlayer("MPC-BE", MpcBeFallbackPath, true);
    }

    /// <summary>
    /// PM-064: whether a player executable can open an M3U playlist. Matches
    /// only known executable basenames; any unknown/custom player, the
    /// Windows shell default handler, or a blank path returns false.
    /// </summary>
    public static bool IsPlaylistCapablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var fileName = Path.GetFileName(path.Trim().Trim('"'));
        return !string.IsNullOrEmpty(fileName) && PlaylistCapableExecutables.Contains(fileName);
    }
}
