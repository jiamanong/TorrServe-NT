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
///   1. Cold launch — the EXE is started by the shell with the activation
///      payload as <c>argv[1]</c>. The base class
///      <see cref="Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent"/>
///      exposes the same payload via
///      <see cref="Microsoft.Windows.AppLifecycle.AppActivationArguments"/>
///      so we route both sources through the same
///      <see cref="IAppActivationParser"/> and the same handler.
///   2. Reactivation — the EXE is already running and the shell fires a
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

    public WindowsAppActivationService(IAppActivationParser parser)
    {
        _parser = parser ?? throw new ArgumentNullException(nameof(parser));
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException(
                "WindowsAppActivationService must be created on the UI thread.");
    }

    /// <summary>
    /// Turn a concrete <see cref="Microsoft.Windows.AppLifecycle.AppActivationArguments"/>
    /// into a parsed list of <see cref="AppActivationRequest"/>. Returns an
    /// empty list when the args carry no payload (the normal Library cold
    /// start) or when the payload is malformed (parser already rejected it).
    /// Never throws.
    ///
    /// W07.4 review-fix #1: this method now takes the activation args as a
    /// parameter rather than re-reading them via
    /// <c>AppInstance.GetCurrent().GetActivatedEventArgs()</c>. The previous
    /// design silently dropped redirected warm-launch payloads because the
    /// running instance's <c>GetActivatedEventArgs()</c> returns the args
    /// the running process was started with, not the args of a redirected
    /// activation delivered later via <c>AppInstance.Activated</c>. Callers
    /// now supply the exact args they observed: <see cref="MainWindow"/>
    /// supplies the cold-launch args from <c>AppInstance.GetCurrent()</c>;
    /// <see cref="App.OnRedirectedActivation"/> supplies the args delivered
    /// by the <c>Activated</c> event.
    /// </summary>
    public IReadOnlyList<AppActivationRequest> Capture(
        Microsoft.Windows.AppLifecycle.AppActivationArguments args)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(args);
            return ExtractActivationData(args, fallbackToCommandLine: true) is { } cli
                ? _parser.Parse(cli)
                : Array.Empty<AppActivationRequest>();
        }
        catch (Exception ex)
        {
            // The activation payload is untrusted. Surface the failure
            // category through Debug only — the caller is responsible for
            // any user-visible feedback via the Library InfoBar once the
            // router sees the empty list.
            System.Diagnostics.Debug.WriteLine(
                $"[WindowsAppActivationService] Capture failed: {ex.GetType().Name}: {ex.Message}");
            return Array.Empty<AppActivationRequest>();
        }
    }

    private IEnumerable<string>? ExtractActivationData(
        Microsoft.Windows.AppLifecycle.AppActivationArguments args,
        bool fallbackToCommandLine)
    {
        // Extract the string payload (magnet URI or .torrent path) from
        // the WinAppSDK activation args.
        //
        // WinAppSDK 2.6.5 does not transitively expose
        // Windows.ApplicationModel.Activation.IFileActivatedEventArgs /
        // IProtocolActivatedEventArgs to a net10.0-windows unpackaged
        // project without the optional Microsoft.Windows.SDK.NET.Ref
        // targeting pack (10.0.22000.56). The runtime types ARE loaded
        // (args.Data is a non-null WinRT projection whose interface
        // resolves at runtime), but the C# compiler cannot bind to them.
        //
        // We bridge the gap with `dynamic` so the runtime binder walks
        // the WinRT projection at execution time. Each branch is wrapped
        // in try/catch so a malformed payload degrades to an empty result
        // (parser already rejects unknown args) instead of crashing the
        // dispatcher on shell input.
        //
        // Cold-launch path (fallbackToCommandLine=true): the Launch and
        // File activations for an unpackaged WinAppSDK EXE reach the
        // process command line as argv (via shell\open\command "%1").
        // If the dynamic cast to the File args interface fails — because
        // the runtime projection's type name moved, or the args carry no
        // file — we fall back to Environment.GetCommandLineArgs() so
        // cold launch continues to work even when the WinRT shape is
        // not what we expect.
        //
        // Warm-launch path (fallbackToCommandLine=false): the running
        // instance's argv is the cold-launch argv and never changes;
        // using it here would re-process the original payload. The
        // redirected args ARE the only source of truth for a warm
        // activation, so we return an empty result if Data cannot be
        // shaped — the parser will drop it and the user can still
        // paste a magnet or pick a .torrent from inside the app.
        switch (args.Kind)
        {
            case Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Protocol:
            {
                // W07.4 review-fix #2: the payload for Kind=Protocol is an
                // IProtocolActivatedEventArgs instance, NOT a Uri. The
                // magnet URI lives in args.Data.Uri (per Microsoft Learn
                // Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs.Uri).
                // Calling ToString() on the wrapper returns the type name
                // ("Windows.ApplicationModel.Activation.ProtocolActivatedEventArgs")
                // and the magnet URI is lost. Walk the wrapper with
                // dynamic — the runtime projection is loaded even though
                // the C# compiler cannot bind to it without the optional
                // Microsoft.Windows.SDK.NET.Ref targeting pack.
                if (args.Data is null) return Array.Empty<string>();
                try
                {
                    dynamic data = args.Data;
                    // CsWinRT projects Windows.Foundation.Uri as System.Uri,
                    // so .AbsoluteUri is the stable, normalized magnet URI
                    // (e.g. "magnet:?xt=urn:btih:...").
                    var uri = (System.Uri?)data.Uri;
                    if (uri is null || string.IsNullOrEmpty(uri.AbsoluteUri))
                    {
                        System.Diagnostics.Debug.WriteLine(
                            "[WindowsAppActivationService] Protocol-activation payload had no Uri; dropping.");
                        return Array.Empty<string>();
                    }
                    return new[] { uri.AbsoluteUri };
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[WindowsAppActivationService] Protocol-activation dynamic cast failed: {ex.GetType().Name}: {ex.Message}");
                    return Array.Empty<string>();
                }
            }

            case Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File:
            {
                // IFileActivatedEventArgs.Files is a Windows.Foundation.Collections.IVectorView<IStorageItem>.
                // CsWinRT projects it as IReadOnlyList<object> here; index 0 is the first file the
                // shell handed us. Each IStorageItem exposes .Path as a string.
                if (args.Data is null) return Array.Empty<string>();
                try
                {
                    dynamic data = args.Data;
                    var files = data.Files;
                    if (files is null) return Array.Empty<string>();
                    var first = files[0];
                    string? path = first?.Path;
                    if (string.IsNullOrEmpty(path))
                    {
                        // Cold launch: argv carries the file path via shell\open\command "%1".
                        // Warm launch: argv is the cold-launch argv and never changes; the
                        // redirected payload is the only source of truth, so fall through
                        // to an empty result rather than re-process the original payload.
                        return fallbackToCommandLine
                            ? Environment.GetCommandLineArgs()
                            : Array.Empty<string>();
                    }
                    return new[] { path };
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[WindowsAppActivationService] File-activation dynamic cast failed: {ex.GetType().Name}: {ex.Message}");
                    return fallbackToCommandLine
                        ? Environment.GetCommandLineArgs()
                        : Array.Empty<string>();
                }
            }

            case Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Launch:
            default:
                // Plain Launch carries the original argv. The parser drops
                // the EXE path (no magnet prefix, no .torrent extension)
                // and any user-supplied argument that is neither a
                // recognized magnet URI nor a path ending in .torrent.
                return Environment.GetCommandLineArgs();
        }
    }

    /// <summary>
    /// Routes a parsed activation list through <see cref="IAppActivationRouter"/>
    /// on the UI thread. Safe to call from any thread — the actual
    /// router call is marshalled through the captured
    /// <see cref="DispatcherQueue"/>.
    /// </summary>
    public Task RouteAsync(IAppActivationRouter router, IReadOnlyList<AppActivationRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) return Task.CompletedTask;

        var tcs = new TaskCompletionSource();
        var queued = _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                foreach (var request in requests)
                {
                    await router.RouteAsync(request).ConfigureAwait(true);
                }
                tcs.SetResult();
            }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (!queued)
        {
            // Dispatcher is gone (process shutdown). Reject silently so
            // we never block teardown on activation.
            tcs.SetResult();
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
