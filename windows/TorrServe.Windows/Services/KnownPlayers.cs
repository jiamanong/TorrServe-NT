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
/// </summary>
public static class KnownPlayers
{
    public record struct DetectedPlayer(string DisplayName, string Path);

    private static readonly (string DisplayName, string Path)[] ProbePaths =
    {
        ("MPC-BE (64-bit)", @"C:\Program Files\MPC-BE x64\mpc-be64.exe"),
        ("MPC-BE (32-bit)", @"C:\Program Files\MPC-BE\mpc-be.exe"),
        ("MPC-HC (64-bit)", @"C:\Program Files\MPC-HC\mpc-hc64.exe"),
        ("MPC-HC (32-bit)", @"C:\Program Files (x86)\MPC-HC\mpc-hc.exe"),
        ("VLC",             @"C:\Program Files\VLC\vlc.exe"),
        ("VLC (32-bit)",    @"C:\Program Files (x86)\VideoLAN\VLC\vlc.exe"),
        ("PotPlayer 64",    @"C:\Program Files\DAUM\PotPlayer\PotPlayer64.exe"),
        ("PotPlayer 32",    @"C:\Program Files (x86)\DAUM\PotPlayer\PotPlayer.exe"),
        ("SMPlayer",        @"C:\Program Files\SMPlayer\smplayer.exe"),
    };

    public const string MpcBeFallbackPath = @"C:\Program Files\MPC-BE\mpc-be64.exe";

    public static DetectedPlayer[] DetectInstalled() =>
        ProbePaths.Where(p => File.Exists(p.Path))
                  .Select(p => new DetectedPlayer(p.DisplayName, p.Path))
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
        return new DetectedPlayer("MPC-BE", MpcBeFallbackPath);
    }
}
