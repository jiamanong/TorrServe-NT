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
}
