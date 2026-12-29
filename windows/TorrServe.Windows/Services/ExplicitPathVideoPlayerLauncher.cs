using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Services;
using TorrServe.Windows.Settings;

namespace TorrServe.Windows.Services;

/// <summary>
/// Launches a stream URL via the user-picked video player executable path stored
/// in <see cref="PlayerSettings"/>. The path is resolved per-call (not at
/// construction time) so the user can change the player in Settings and the next
/// Play click uses the new path without restarting the app.
/// <para>
/// When no path is set, or the path is missing on disk, returns
/// <see cref="PlaybackOutcome.NoHandler"/>. The library surfaces this through
/// its InfoBar with a "Pick a player in Settings → Playback"
/// hint. This eliminates the silent-shell-execute-to-browser behaviour that the
/// stock Win11 HTTP handler would otherwise produce.
/// </para>
/// <para>
/// W09.10: when the user explicitly picks "System default" in Settings →
/// Playback (<see cref="PlayerSettings.IsSystemDefault"/>), the URL is handed to
/// the Windows shell instead - the counterpart of macOS
/// <c>ExternalPlayerChoice.systemDefault</c> (<c>NSWorkspace.shared.open</c>).
/// It is an opt-in choice, so the NoHandler path above still wins whenever no
/// specific player is configured.
/// S1.2: system-handler / explicit-player paths share a single
/// scheme+extension allowlist via <see cref="IsSupportedUri"/>; anything
/// outside {http, https, file} or with a non-video extension is rejected
/// before reaching the shell so a local .lnk / .exe / .bat cannot be
/// launched through Watch on a completed download.
/// </para>
/// </summary>
public sealed class ExplicitPathVideoPlayerLauncher : IVideoPlayerLauncher
{
    // S1.2: shared scheme allowlist for both launch modes (system handler +
    // explicit player). Anything outside this set is rejected before reaching
    // Process.Start so a malicious or accidental URI cannot be handed to the
    // shell.
    private static readonly IReadOnlySet<string> AllowedSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "file"
    };

    // S1.2: deny-list checked BEFORE the positive allowlist. Windows silently
    // launches scripts / shortcuts / installers when UseShellExecute=true is
    // paired with a matching extension — and the SmartScreen bypass only
    // requires the file extension, not the actual content. Anything in this
    // set fails the local-file check regardless of the trailing extension.
    private static readonly IReadOnlySet<string> BlockedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".msi", ".msp", ".scr", ".pif", ".lnk", ".url", ".reg",
        ".hta", ".cpl"
    };

    private readonly IAppSettingsStore _store;

    public ExplicitPathVideoPlayerLauncher(IAppSettingsStore store)
    {
        _store = store;
    }

    public async Task<PlaybackOutcome> LaunchAsync(System.Uri streamUri, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = await PlayerSettings.GetModeAsync(_store, cancellationToken).ConfigureAwait(false);
        if (PlayerSettings.IsSystemDefault(mode))
            return await LaunchWithSystemHandler(streamUri).ConfigureAwait(false);
        var path = await PlayerSettings.GetAsync(_store, cancellationToken).ConfigureAwait(false);
        return await LaunchInternalAsync(streamUri, path, cancellationToken).ConfigureAwait(false);
    }

    // W10.22 integration: context-menu "Open in another player" submenu.
    // Accepts an explicit player path so the choice does not mutate the
    // user-picked default in PlayerSettings. Path validation + process
    // spawn are shared with LaunchAsync via LaunchInternalAsync so the
    // failure modes (NoHandler / Failed / Launched) stay aligned.
    public Task<PlaybackOutcome> LaunchWithPlayerAsync(System.Uri streamUri, string playerPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return LaunchInternalAsync(streamUri, playerPath, cancellationToken);
    }

    // PM-063: playlist launch. The stream allowlist above deliberately rejects
    // .m3u8 (not a video extension), so a generated playlist is handled here
    // with its own strict checks: existing local .m3u8 file + existing .exe.
    public Task<PlaybackOutcome> LaunchPlaylistAsync(string playlistPath, string playerPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(playlistPath)
            || !File.Exists(playlistPath)
            || !string.Equals(Path.GetExtension(playlistPath), ".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(PlaybackOutcome.Failed);
        }
        if (string.IsNullOrWhiteSpace(playerPath) || !File.Exists(playerPath))
        {
            return Task.FromResult(PlaybackOutcome.NoHandler);
        }
        if (!string.Equals(Path.GetExtension(playerPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(PlaybackOutcome.Failed);
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = playerPath,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(playerPath) ?? string.Empty,
            };
            psi.ArgumentList.Add(playlistPath);
            using var _ = Process.Start(psi);
            return Task.FromResult(PlaybackOutcome.Launched);
        }
        catch (Win32Exception) { return Task.FromResult(PlaybackOutcome.Failed); }
        catch (System.Exception) { return Task.FromResult(PlaybackOutcome.Failed); }
    }

    // S1.2: local-path validation shared by Watch (OfflineViewModel.WatchAsync)
    // and IsSupportedUri. Rejects:
    //  - device / namespace paths (\\?\, \\.\, \??\)
    //  - alternate data streams (any ':' past index 1)
    //  - paths whose file name is empty
    //  - any segment ending in '.' or ' ' (Windows silently trims trailing
    //    dots/spaces before extension lookup, defeating ext checks)
    //  - extensions in BlockedExtensions
    //  - double-extension tricks (foo.mp4.exe, foo.mp4.lnk) via stem check
    // Returns true only when the final extension is in
    // MediaFilename.VideoExtensions.
    public static bool IsSupportedLocalFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (System.Exception) { return false; }
        if (full.StartsWith(@"\\?\") || full.StartsWith(@"\\.\") || full.StartsWith(@"\??\"))
            return false;
        // Drive-letter colon lives at index 1; any ':' past that is an
        // alternate data stream marker. UNC paths have no colon at all.
        if (full.Length > 2 && full.IndexOf(':', 2) >= 0) return false;
        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name)) return false;
        // Reject segments ending in '.' or ' ' before extension lookup —
        // Windows silently strips trailing dots/spaces when opening the
        // file, so "video.mp4." would match the allowlist as ".mp4" but
        // resolve on disk to a totally different file (or a directory).
        foreach (var segment in full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == "." || segment == "..") continue;
            if (segment[^1] == '.' || segment[^1] == ' ') return false;
        }
        var ext = Path.GetExtension(name);
        if (string.IsNullOrEmpty(ext)) return false;
        if (BlockedExtensions.Contains(ext)) return false;
        // Double-extension check: if the stem still has a blocked-extension
        // tail (e.g. "video.mp4.exe" → stem "video.mp4", second ext ".exe"),
        // reject regardless of the trailing extension.
        if (ext.Length < name.Length)
        {
            var stem = name[..^ext.Length];
            var secondExt = Path.GetExtension(stem);
            if (!string.IsNullOrEmpty(secondExt) && BlockedExtensions.Contains(secondExt))
                return false;
        }
        return MediaFilename.VideoExtensions.Contains(ext);
    }

    // S1.2: URI validation shared by LaunchWithSystemHandler and
    // LaunchInternalAsync. http/https require a non-empty host; file
    // delegates to IsSupportedLocalFile (UNC file URIs included). Anything
    // else (custom schemes, userinfo) is rejected before reaching the shell.
    public static bool IsSupportedUri(System.Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (!AllowedSchemes.Contains(uri.Scheme)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.IsFile) return IsSupportedLocalFile(uri.LocalPath);
        return !string.IsNullOrEmpty(uri.Host);
    }

    // W09.10: the explicit "System default" choice. UseShellExecute=true is the
    // only way to reach the Windows handler for an http:// or file:// URL;
    // AbsoluteUri keeps the percent-encoded form so paths with spaces survive
    // (same reasoning as the ArgumentList comment below).
    private static Task<PlaybackOutcome> LaunchWithSystemHandler(System.Uri target)
    {
        // S1.2: gate BEFORE Process.Start so an unsupported scheme / a
        // local file with a dangerous extension cannot reach the shell.
        if (!IsSupportedUri(target)) return Task.FromResult(PlaybackOutcome.Failed);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = target.AbsoluteUri,
                UseShellExecute = true,
            };
            using var _ = Process.Start(psi);
            return Task.FromResult(PlaybackOutcome.Launched);
        }
        catch (Win32Exception) { return Task.FromResult(PlaybackOutcome.Failed); }
        catch (System.Exception) { return Task.FromResult(PlaybackOutcome.Failed); }
    }

    private static Task<PlaybackOutcome> LaunchInternalAsync(System.Uri streamUri, string? path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // S1.2: gate before the player-path checks so an unsupported URI is
        // rejected with Failed (not NoHandler) regardless of whether a player
        // is configured. Shared with LaunchWithSystemHandler.
        if (!IsSupportedUri(streamUri)) return Task.FromResult(PlaybackOutcome.Failed);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Task.FromResult(PlaybackOutcome.NoHandler);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                // GUI players (VLC / mpv / MPC-HC) must show their window. The
                // ProcessStartInfo.WindowStyle / CreateNoWindow flags previously
                // set here hid the window for GUI processes; removed in W06.1
                // review-fix #2 so the launched player is visible.
                WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            };
            // S-F review-fix #3: AbsoluteUri returns the percent-encoded form
            // (Uri.ToString() returns the unescaped form, which breaks players like
            // VLC for paths containing whitespace — the player URI parser splits on
            // the raw space and rejects the path).
            psi.ArgumentList.Add(streamUri.AbsoluteUri);
            using var _ = Process.Start(psi);
            return Task.FromResult(PlaybackOutcome.Launched);
        }
        catch (Win32Exception) { return Task.FromResult(PlaybackOutcome.Failed); }
        // Catch-all maps anything unexpected (UnauthorizedAccessException
        // on a locked binary, PathTooLongException, etc.) to Failed so the
        // existing InfoBar pattern still surfaces the outcome. The
        // previous implementation only caught Win32Exception.
        catch (System.Exception) { return Task.FromResult(PlaybackOutcome.Failed); }
    }
}
