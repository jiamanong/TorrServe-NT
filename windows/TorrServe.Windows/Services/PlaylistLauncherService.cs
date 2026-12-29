using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services.Playlists;

namespace TorrServe.Windows.Services;

/// <summary>
/// PM-063: selection + launch orchestration for generated M3U playlists.
/// Pure generation lives in <see cref="PlaylistBuilder"/> /
/// <see cref="PlaylistFileStore"/>; player capability lives in
/// <see cref="KnownPlayers"/>; this service wires them together for one
/// torrent and one explicit player path.
/// </summary>
public sealed class PlaylistLauncherService
{
    public const string DirectoryName = "TorrServePlaylists";

    private readonly ITorrServerClient _client;
    private readonly IVideoPlayerLauncher _launcher;
    private readonly string _playlistDirectory;

    public PlaylistLauncherService(
        ITorrServerClient client,
        IVideoPlayerLauncher launcher,
        string? playlistDirectory = null)
    {
        _client = client;
        _launcher = launcher;
        _playlistDirectory = string.IsNullOrWhiteSpace(playlistDirectory)
            ? DefaultPlaylistDirectory()
            : playlistDirectory!;
    }

    public string PlaylistDirectory => _playlistDirectory;

    public static string DefaultPlaylistDirectory()
        => Path.Combine(Path.GetTempPath(), DirectoryName);

    /// <summary>
    /// Builds and launches a playlist for <paramref name="torrent"/> with an
    /// explicit playlist-capable <paramref name="playerPath"/>. RR-015: the
    /// generated file is never deleted right after Process.Start - the child
    /// player starts asynchronously and needs time to open the playlist. Both
    /// successful and failed launches leave the owned UUID file for the
    /// existing 7-day pruner (and no user/foreign file is ever touched).
    /// </summary>
    public async Task<PlaybackOutcome> LaunchAsync(
        NativeTorrent torrent,
        PlaylistMode mode,
        string playerPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (torrent is null) return PlaybackOutcome.Failed;
        if (string.IsNullOrWhiteSpace(playerPath)) return PlaybackOutcome.NoHandler;
        if (!File.Exists(playerPath)) return PlaybackOutcome.NoHandler;
        // PM-064: no false-positive compatibility - only known playlist-capable
        // executables may open a generated playlist.
        if (!KnownPlayers.IsPlaylistCapablePath(playerPath)) return PlaybackOutcome.Failed;

        var playable = torrent.PlayableFiles;
        if (playable.Count == 0) return PlaybackOutcome.Failed;

        // Playlist URLs are TorrServer stream URLs: always http/https and
        // without embedded credentials. Anything else is rejected up front.
        var urls = new List<Uri>(playable.Count);
        foreach (var file in playable)
        {
            var uri = _client.GetStreamUri(torrent, file);
            if (!PlaylistBuilder.IsSafePlaylistUrl(uri))
            {
                throw new PlaylistBuildException(
                    PlaylistBuildError.InvalidUrl,
                    "Playlist URL must be an absolute http/https URL without credentials.");
            }
            urls.Add(uri!);
        }

        var startIndex = 0;
        if (mode == PlaylistMode.FromFurthestViewed)
        {
            var viewedIds = await TryGetViewedIdsAsync(torrent.Hash, cancellationToken).ConfigureAwait(false);
            startIndex = PlaylistBuilder.ResolveStartIndex(playable.Select(file => file.Id).ToList(), viewedIds);
        }

        var entries = new List<PlaylistEntry>(playable.Count - startIndex);
        for (var i = startIndex; i < playable.Count; i++)
        {
            entries.Add(new PlaylistEntry(urls[i], playable[i].DisplayName));
        }

        var content = PlaylistBuilder.Build(entries);

        // Best-effort housekeeping before writing a fresh file.
        try { PlaylistFileStore.Prune(_playlistDirectory, DateTime.UtcNow, PlaylistFileStore.DefaultMaxAge); }
        catch { }

        EnsureRestrictedDirectory(_playlistDirectory);
        var path = PlaylistFileStore.WriteAtomic(_playlistDirectory, content);
        // RR-015: Process.Start returning does not mean the player opened the
        // file. Keep the playlist for the player (both success and failure)
        // and let the owned-file pruner reclaim it after 7 days.
        return await _launcher.LaunchPlaylistAsync(path, playerPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes stale own playlists (>7 days). Returns count removed.</summary>
    public int PruneStalePlaylists(DateTime utcNow)
        => PlaylistFileStore.Prune(_playlistDirectory, utcNow, PlaylistFileStore.DefaultMaxAge);

    private async Task<IReadOnlySet<int>> TryGetViewedIdsAsync(string hash, CancellationToken cancellationToken)
    {
        try
        {
            var viewed = await _client.GetViewedFilesAsync(hash, cancellationToken).ConfigureAwait(false);
            return viewed
                .Where(entry => string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.FileIndex)
                .ToHashSet();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // MatriX /viewed unavailable or older server: documented safe
            // fallback is to start from the beginning (empty viewed set).
            return new HashSet<int>();
        }
    }

    // Restrict the playlist folder to the current user (no inherited ACLs).
    // Files created inside inherit the user-only rule. Best effort: %TEMP% is
    // already user-scoped, so a file system that rejects ACL edits still gets
    // a user-private folder rather than failing the launch.
    private static void EnsureRestrictedDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        try
        {
            var info = new DirectoryInfo(directory);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var user = WindowsIdentity.GetCurrent().User;
            if (user is not null)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    user,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
            info.SetAccessControl(security);
        }
        catch (Exception)
        {
        }
    }
}
