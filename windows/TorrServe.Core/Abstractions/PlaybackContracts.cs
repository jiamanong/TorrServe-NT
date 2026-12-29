using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Abstractions;

public enum PlaybackOutcome
{
    Launched,
    NoHandler,
    Failed,
    Cancelled,
}

public interface IVideoPlayerLauncher
{
    Task<PlaybackOutcome> LaunchAsync(System.Uri streamUri, CancellationToken cancellationToken = default);

    /// <summary>
    /// W10.22 integration: launch <paramref name="streamUri"/> with an
    /// ad-hoc <paramref name="playerPath"/> without changing the user's
    /// stored default. Used by the Library context menu's
    /// "Open in another player" submenu so a one-shot choice does not
    /// overwrite the user-picked player in Settings. Falls back to
    /// <see cref="PlaybackOutcome.NoHandler"/> when the path is blank or
    /// the file does not exist.
    /// </summary>
    Task<PlaybackOutcome> LaunchWithPlayerAsync(System.Uri streamUri, string playerPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// PM-063: launch a generated <c>.m3u8</c> playlist file with a specific
    /// player executable. The playlist path is validated as an existing
    /// local <c>.m3u8</c> and the player path as an existing <c>.exe</c>
    /// before the process starts; the existing stream allowlist is untouched.
    /// </summary>
    Task<PlaybackOutcome> LaunchPlaylistAsync(string playlistPath, string playerPath, CancellationToken cancellationToken = default);
}
