using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Models;

namespace TorrServe.Core.Abstractions;

/// <summary>
/// W07.4: platform-neutral sink for one parsed <see cref="AppActivationRequest"/>.
/// The Windows service (<c>WindowsAppActivationService</c>) is the only
/// caller; the implementation lives next to the UI it drives so the
/// Core project stays free of WinUI references.
///
/// Routing rules:
///   - <see cref="AppActivationKind.Magnet"/>: forward to the Library magnet
///     workflow. The magnet URI is untrusted shell input — the parser
///     already validated the <c>magnet:?</c> prefix, but the receiver
///     (LibraryViewModel.AddMagnetAsync) must still surface any
///     downstream TorrServer rejection via the existing InfoBar.
///   - <see cref="AppActivationKind.Torrent"/>: forward to the Library
///     .torrent file workflow. Same trust boundary; the receiver opens
///     the file and reports any <c>FileNotFoundException</c> /
///     <c>IOException</c> through the existing InfoBar so the user sees
///     why a stale activation did not lead to an add.
///   - <see cref="AppActivationKind.None"/>: no-op.
/// </summary>
public interface IAppActivationRouter
{
    Task RouteAsync(AppActivationRequest request, CancellationToken cancellationToken = default);
}
