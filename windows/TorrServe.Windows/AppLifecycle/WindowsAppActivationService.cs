using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.AppLifecycle;

/// <summary>
/// W07.4 vertical slice: feed parsed activation payloads from
/// <see cref="IAppActivationParser"/> into the Library workflow at exactly
/// one place. The split keeps WinUI-only plumbing (single-instance
/// reactivation via <c>Microsoft.Windows.AppLifecycle.AppInstance</c>,
/// marshalling onto the UI dispatcher, navigation back to Library) inside
/// this Windows project so the rest of the app talks to a small
/// platform-neutral surface.
///
/// Activation comes from two sources:
///   1. Cold launch - the EXE is started by the shell with the activation
///      payload as <c>argv[1]</c>. The base class
///      <see cref="Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent"/>
///      exposes the same payload via
///      <see cref="Microsoft.Windows.AppLifecycle.AppActivationArguments"/>
///      so we route both sources through the same
///      <see cref="IAppActivationParser"/> and the same handler.
///   2. Reactivation - the EXE is already running and the shell fires a
///      second activation. <see cref="Microsoft.Windows.AppLifecycle.AppInstance.RedirectActivationToAsync"/>
///      hands the new payload to the running instance. We re-run the
///      parser on the redirected args and route them through the same
///      handler. The original window is brought to the foreground by the
///      WinUI runtime before the redirected payload arrives.
///
/// We deliberately do NOT touch TorrServer lifecycle here: opening a
/// torrent requires the Library workflow to fetch the file list and the
/// user to confirm. <see cref="IAppActivationRouter"/> is the only caller
/// of <see cref="LibraryViewModel"/>; it owns the navigation + the UI
/// feedback (existing red InfoBar via <c>LibraryViewModel.ReportError</c>
/// on failure, existing Library magnet/textbox for the magnet case so the
/// user sees the URI land in the field, existing Add .torrent flyout for
/// the torrent case via <c>AddTorrentFileAsync</c>).
/// </summary>
public sealed class WindowsAppActivationService : IDisposable
{
    private readonly IAppActivationParser _parser;
    private readonly DispatcherQueue _dispatcher;
    private readonly SerialTaskQueue _routeQueue = new();

    public WindowsAppActivationService(IAppActivationParser parser)
    {
        _parser = parser ?? throw new ArgumentNullException(nameof(parser));
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException(
                "WindowsAppActivationService must be created on the UI thread.");
    }

    /// <summary>
    /// Cold-launch capture: turn the primary instance's activation args into
    /// parsed requests. When the launch payload carries no usable command
    /// line the process's own command line may be used, because for a cold
    /// launch it is the same payload the shell started us with.
    /// </summary>
    public IReadOnlyList<AppActivationRequest> Capture(
        Microsoft.Windows.AppLifecycle.AppActivationArguments args)
        => CaptureCore(args, fallbackToCommandLine: true);

    /// <summary>
    /// Redirected (warm) activation capture: the redirected payload is the
    /// only source of truth. The running process's command line is its
    /// original cold-launch argv and must never be used as a fallback here,
    /// or every warm activation would re-process (or drop) the primary's
    /// original payload instead of the newly redirected one.
    /// </summary>
    public IReadOnlyList<AppActivationRequest> CaptureRedirected(
        Microsoft.Windows.AppLifecycle.AppActivationArguments args)
        => CaptureCore(args, fallbackToCommandLine: false);

    private IReadOnlyList<AppActivationRequest> CaptureCore(
        Microsoft.Windows.AppLifecycle.AppActivationArguments args,
        bool fallbackToCommandLine)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(args);
            return _parser.Parse(ExtractActivationData(args, fallbackToCommandLine));
        }
        catch (Exception ex)
        {
            // The activation payload is untrusted. Surface the failure
            // category through Debug only - the caller is responsible for
            // any user-visible feedback via the Library InfoBar once the
            // router sees the empty list.
            System.Diagnostics.Debug.WriteLine(
                $"[WindowsAppActivationService] Capture failed: {ex.GetType().Name}: {ex.Message}");
            return Array.Empty<AppActivationRequest>();
        }
    }

    private static IReadOnlyList<string> ExtractActivationData(
        Microsoft.Windows.AppLifecycle.AppActivationArguments args,
        bool fallbackToCommandLine)
    {
        // The activation data is read through the strongly typed Windows
        // SDK projections. The previous `dynamic` member access did not
        // yield a command line for the WinAppSDK LaunchActivatedEventArgs
        // object, which silently pushed every warm redirect into the
        // process-argv fallback below.
        switch (args.Kind)
        {
            case Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Protocol:
            {
                if (args.Data is global::Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocol)
                {
                    var uri = protocol.Uri?.AbsoluteUri;
                    if (!string.IsNullOrEmpty(uri)) return new[] { uri };
                }
                return Array.Empty<string>();
            }

            case Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File:
            {
                if (args.Data is global::Windows.ApplicationModel.Activation.IFileActivatedEventArgs file)
                {
                    var files = file.Files;
                    var path = files is { Count: > 0 } ? files[0]?.Path : null;
                    if (!string.IsNullOrEmpty(path)) return new[] { path };
                }
                // Cold launch: argv carries the file path via shell\open\command "%1".
                // Warm launch: argv is the cold-launch argv and never changes.
                return fallbackToCommandLine
                    ? Environment.GetCommandLineArgs()
                    : Array.Empty<string>();
            }

            case Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Launch:
            default:
            {
                // Plain Launch carries the full Win32 command line in the
                // WinAppSDK LaunchActivatedEventArgs payload. For a redirected
                // warm activation that payload belongs to the secondary
                // process, so prefer it over Environment.GetCommandLineArgs()
                // (which would re-read the primary process's original argv).
                // The parser ignores the EXE path and accepts only magnet URIs
                // or .torrent paths.
                var launchCommandLine = (args.Data
                    as global::Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs)?.Arguments;
                return ResolveLaunchArguments(
                    launchCommandLine,
                    fallbackToCommandLine,
                    Environment.GetCommandLineArgs());
            }
        }
    }

    /// <summary>
    /// Chooses the argument tokens for a Launch activation. A non-empty
    /// activation command line always wins. Only a cold launch may fall back
    /// to the current process's command line; a redirected launch with no
    /// usable payload resolves to no arguments.
    /// </summary>
    internal static IReadOnlyList<string> ResolveLaunchArguments(
        string? launchCommandLine,
        bool fallbackToCommandLine,
        IReadOnlyList<string> processCommandLine)
    {
        if (!string.IsNullOrWhiteSpace(launchCommandLine))
        {
            var parsed = TorrServe.Windows.Services.IntegrationOwnership.SplitCommandLine(launchCommandLine);
            if (parsed.Count > 0) return parsed;
        }
        return fallbackToCommandLine && processCommandLine is not null
            ? processCommandLine
            : Array.Empty<string>();
    }

    /// <summary>
    /// Routes a parsed activation list through <see cref="IAppActivationRouter"/>
    /// on the UI thread. Calls are serialized in arrival order so rapid
    /// activations cannot interleave in the Library workflow, and each
    /// request is attempted exactly once even when an earlier request throws.
    /// </summary>
    public Task RouteAsync(IAppActivationRouter router, IReadOnlyList<AppActivationRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) return Task.CompletedTask;
        return _routeQueue.Enqueue(() => RouteOnDispatcherAsync(router, requests));
    }

    private Task RouteOnDispatcherAsync(IAppActivationRouter router, IReadOnlyList<AppActivationRequest> requests)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                foreach (var request in requests)
                {
                    try
                    {
                        await router.RouteAsync(request).ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        // A failing request must not block the remaining
                        // requests in this batch or any later activation in
                        // the serial queue.
                        System.Diagnostics.Debug.WriteLine(
                            $"[WindowsAppActivationService] Route failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        if (!queued)
        {
            // Dispatcher is gone (process shutdown). Reject silently so
            // we never block teardown on activation.
            tcs.TrySetResult();
        }
        return tcs.Task;
    }

    public void Dispose()
    {
        // No managed resources to release; the dispatcher reference is
        // captured, not owned. Listed for IDisposable parity with other
        // lifecycle services.
    }
}
