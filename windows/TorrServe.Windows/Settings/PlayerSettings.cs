using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the user-picked video player executable path used by
/// <see cref="ExplicitPathVideoPlayerLauncher"/>. Returns null when no player
/// is configured (caller should surface a "no player configured" InfoBar via
/// the existing error pipeline).
/// <para>
/// W09.10: the macOS port has one more playback choice - "macOS Default"
/// (<c>ExternalPlayerChoice.systemDefault</c>, resolved by
/// <c>ExternalPlayerLauncher.open</c> via <c>NSWorkspace</c>). Windows players
/// are arbitrary executables rather than bundle identifiers, so the path stays
/// the identity of a specific player and <see cref="ModeKey"/> records only the
/// one choice that is not a path: handing the URL to the Windows shell handler.
/// An absent mode means <see cref="ModePath"/>, so existing settings keep
/// working unchanged.
/// </para>
/// </summary>
public static class PlayerSettings
{
    public const string Key = "LibraryPreferredPlayerPath";

    public const string ModeKey = "LibraryPreferredPlayerMode";

    // V-15-rf2: user-added executables outside KnownPlayers, kept apart from
    // the active choice so picking another default does not erase them.
    // Mirrors Swift keeping libraryCustomPlayerPathKey independent of libraryPlayerKey.
    public const string CustomPathsKey = "LibraryCustomPlayerPaths";

    /// <summary>A specific executable from <see cref="Key"/> is launched.</summary>
    public const string ModePath = "path";

    /// <summary>The URL is handed to the Windows default handler.</summary>
    public const string ModeSystem = "system";

    public static async ValueTask<string?> GetAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<string>(Key, cancellationToken).ConfigureAwait(false);

    public static ValueTask SetAsync(IAppSettingsStore store, string playerPath, CancellationToken cancellationToken = default)
        => store.SetAsync(Key, playerPath, cancellationToken);

    public static ValueTask ClearAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => store.RemoveAsync(Key, cancellationToken);

    public static async ValueTask<string?> GetModeAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<string>(ModeKey, cancellationToken).ConfigureAwait(false);

    public static ValueTask SetModeAsync(IAppSettingsStore store, string mode, CancellationToken cancellationToken = default)
        => store.SetAsync(ModeKey, mode, cancellationToken);

    public static bool IsSystemDefault(string? mode)
        => string.Equals(mode, ModeSystem, StringComparison.Ordinal);

    public static async ValueTask<List<string>> GetCustomPathsAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<List<string>>(CustomPathsKey, cancellationToken).ConfigureAwait(false) ?? new List<string>();

    /// <summary>
    /// Custom executables a player picker lists: saved user-picked paths plus a
    /// legacy non-system default outside KnownPlayers, deduped against detected
    /// players and each other. Shared by Settings Playback and the Library picker.
    /// </summary>
    public static List<string> GetPickerCustomPaths(
        string? mode,
        string? path,
        IReadOnlyList<string> savedCustomPaths,
        IReadOnlyList<TorrServe.Windows.Services.KnownPlayers.DetectedPlayer> installed)
    {
        var result = new List<string>();
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var value = candidate!;
            if (installed.Any(p => SamePath(p.Path, value))) return;
            if (result.Any(existing => SamePath(existing, value))) return;
            result.Add(value);
        }
        foreach (var saved in savedCustomPaths) Add(saved);
        if (!IsSystemDefault(mode)) Add(path);
        return result;
    }

    /// <summary>
    /// Records a user-picked executable so it stays listed after the default
    /// moves to another player. Detected players and normalized duplicates
    /// (case, slash direction, quotes) are ignored.
    /// </summary>
    public static async ValueTask RememberCustomPathAsync(IAppSettingsStore store, string? playerPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playerPath)) return;
        if (Services.KnownPlayers.DetectInstalled().Any(p => SamePath(p.Path, playerPath))) return;
        var paths = await GetCustomPathsAsync(store, cancellationToken).ConfigureAwait(false);
        if (paths.Any(p => SamePath(p, playerPath))) return;
        paths.Add(playerPath!);
        await store.SetAsync(CustomPathsKey, paths, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Call before replacing the active player: a current custom default that
    /// predates the custom list (legacy settings) is saved so it stays listed.
    /// Detected players and System default are ignored by <see cref="RememberCustomPathAsync"/>.
    /// </summary>
    public static async ValueTask RememberCurrentDefaultAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        if (IsSystemDefault(await GetModeAsync(store, cancellationToken).ConfigureAwait(false))) return;
        await RememberCustomPathAsync(store, await GetAsync(store, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// PM-064: player choices that can open an M3U playlist, combining detected
    /// known players with saved custom paths whose executable is known to
    /// support playlists. System default and unknown custom players are
    /// excluded (no false-positive compatibility).
    /// </summary>
    public static List<(string DisplayName, string Path)> GetPlaylistCapablePlayers(
        string? mode,
        string? path,
        IReadOnlyList<string> savedCustomPaths,
        IReadOnlyList<TorrServe.Windows.Services.KnownPlayers.DetectedPlayer> installed)
    {
        var result = new List<(string DisplayName, string Path)>();
        foreach (var player in installed)
        {
            if (!player.SupportsPlaylist || string.IsNullOrWhiteSpace(player.Path)) continue;
            if (result.Any(existing => SamePath(existing.Path, player.Path))) continue;
            result.Add((player.DisplayName, player.Path));
        }
        foreach (var customPath in GetPickerCustomPaths(mode, path, savedCustomPaths, installed))
        {
            if (!Services.KnownPlayers.IsPlaylistCapablePath(customPath)) continue;
            if (result.Any(existing => SamePath(existing.Path, customPath))) continue;
            var name = Path.GetFileNameWithoutExtension(customPath);
            result.Add((string.IsNullOrEmpty(name) ? customPath : name, customPath));
        }
        return result;
    }

    /// <summary>Case-, quote- and slash-insensitive full-path comparison.</summary>
    public static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        var a = left!.Trim().Trim('"');
        var b = right!.Trim().Trim('"');
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
