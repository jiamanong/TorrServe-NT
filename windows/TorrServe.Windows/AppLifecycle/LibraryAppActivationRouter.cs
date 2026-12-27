using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.AppLifecycle;

/// <summary>
/// W07.4 implementation of <see cref="IAppActivationRouter"/> that forwards
/// each parsed activation into the singleton <see cref="LibraryViewModel"/>'s
/// existing magnet / .torrent file workflows. The router is intentionally
/// dumb about UI: it does not navigate, it does not raise dialogs, it does
/// not own a window reference. The Library VM already exposes
/// <see cref="LibraryViewModel.AddMagnetAsync"/> and
/// <see cref="LibraryViewModel.AddTorrentFileAsync"/>; the Library page's
/// existing InfoBar surfaces both success and failure. Navigation to Library
/// is the responsibility of the caller (MainWindow) before the router is
/// invoked, so a reactivation from another page still lands on Library.
/// </summary>
public sealed class LibraryAppActivationRouter : IAppActivationRouter
{
    private readonly IServiceProvider _services;

    public LibraryAppActivationRouter(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    public async Task RouteAsync(AppActivationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var library = _services.GetService(typeof(LibraryViewModel)) as LibraryViewModel;
        if (library is null)
        {
            // Library VM is missing — extremely unlikely on a healthy
            // composition root, but if it happens, fail soft: surface
            // through the Debug log so we never crash the dispatcher on
            // shell input.
            System.Diagnostics.Debug.WriteLine(
                "[LibraryAppActivationRouter] LibraryViewModel is not registered; activation dropped.");
            return;
        }

        switch (request.Kind)
        {
            case AppActivationKind.Magnet:
                if (string.IsNullOrEmpty(request.MagnetUri))
                {
                    library.ReportError(Localization.Loc.Get("Library.Activation.MissingMagnet", "Activation error: missing magnet URI."));
                    return;
                }
                // Mirror the in-app magnet workflow: write the URI into the
                // magnet input so the user sees what landed, then submit.
                // AddMagnetAsync already validates the prefix, surfaces
                // prefix errors via ReportError, and calls RefreshAsync.
                library.MagnetInput = request.MagnetUri;
                await library.AddMagnetAsync(cancellationToken).ConfigureAwait(true);
                return;

            case AppActivationKind.Torrent:
            {
                if (string.IsNullOrEmpty(request.TorrentPath))
                {
                    library.ReportError(Localization.Loc.Get("Library.Activation.MissingTorrentPath", "Activation error: missing torrent path."));
                    return;
                }
                // W07.7 review-fix: wrap the FileStream ctor so any
                // missing-file / locked-file / permission failure surfaces
                // through the Library InfoBar instead of becoming an
                // unobserved Task exception in App.OnRedirectedActivation.
                // The upload pipeline inside AddTorrentFileAsync already
                // catches and reports TorrServer-side failures; this only
                // covers the I/O gate the parser deliberately does not run.
                Stream stream;
                try
                {
                    stream = new FileStream(
                        request.TorrentPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        bufferSize: 81920,
                        useAsync: true);
                }
                catch (FileNotFoundException)
                {
                    library.ReportError(Localization.Loc.Format("Library.Activation.TorrentNotFound", "Activation error: torrent file not found: {0}", request.TorrentPath));
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    library.ReportError(Localization.Loc.Format("Library.Activation.TorrentPathUnavailable", "Activation error: torrent path is unavailable: {0}", request.TorrentPath));
                    return;
                }
                catch (UnauthorizedAccessException ex)
                {
                    library.ReportError(Localization.Loc.Format("Library.Activation.CannotReadTorrent", "Activation error: cannot read torrent file: {0}", ex.Message));
                    return;
                }
                catch (IOException ex)
                {
                    library.ReportError(Localization.Loc.Format("Library.Activation.CannotOpenTorrent", "Activation error: cannot open torrent file: {0}", ex.Message));
                    return;
                }
                using (stream)
                {
                    await library.AddTorrentFileAsync(
                        stream,
                        Path.GetFileName(request.TorrentPath),
                        cancellationToken).ConfigureAwait(true);
                }
                return;
            }

            case AppActivationKind.None:
            default:
                return;
        }
    }
}
