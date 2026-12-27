namespace TorrServe.Core.Models;

/// <summary>
/// Mirrors <c>TorrServerStorageSnapshot</c> from
/// <c>TorrServe-Silicon/Sources/Features/Server/Models/DiagnosticModels.swift:58-68</c>.
/// All sizes are in bytes. Zero means "unknown / not reported" (matches macOS
/// default initializer values; the Swift side also uses 0 as the sentinel).
///
/// S-B close-out: <see cref="SettingsAvailable"/>, <see cref="TorrentsAvailable"/>
/// and <see cref="CacheStateFailures"/> record which TorrServer reads actually
/// succeeded so the UI can show an Unavailable/partial state instead of
/// presenting zero values as real measurements. The macOS original swallows
/// these failures via <c>try?</c>; the flags are additive and do not change any
/// size value.
/// </summary>
public sealed record TorrServerStorageSnapshot(
    long CacheUsed,
    long CacheCapacity,
    long DiskCacheSize,
    long FreeDiskSpace,
    bool DiskCacheEnabled,
    string DiskCachePath)
{
    /// <summary>True when <c>POST /settings</c> answered this snapshot.</summary>
    public bool SettingsAvailable { get; init; }

    /// <summary>True when <c>POST /torrents</c> answered this snapshot.</summary>
    public bool TorrentsAvailable { get; init; }

    /// <summary>Number of active torrents whose <c>POST /cache</c> query failed.</summary>
    public int CacheStateFailures { get; init; }

    /// <summary>W09.15: mirrors macOS <c>DiagnosticModels.swift:66-68</c>.</summary>
    public bool IsLowOnDiskSpace => FreeDiskSpace > 0 && FreeDiskSpace < 10L * 1024 * 1024 * 1024;

    public static TorrServerStorageSnapshot Empty { get; } = new(
        CacheUsed: 0,
        CacheCapacity: 0,
        DiskCacheSize: 0,
        FreeDiskSpace: 0,
        DiskCacheEnabled: false,
        DiskCachePath: "");
}
