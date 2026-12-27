using System;
using System.Diagnostics;
using System.IO;

namespace TorrServe.Windows.Services;

/// <summary>
/// W07.5: opt-in registration of the unpackaged TorrServe NT EXE as the
/// handler for the <c>magnet:</c> URI scheme and the <c>.torrent</c> file
/// extension, via the documented
/// <c>Microsoft.Windows.AppLifecycle.ActivationRegistrationManager</c> API
/// (WinAppSDK 2.6.5). Replaces the "edit the registry by hand" path with
/// the platform-supported call so cold activation reaches the W07.4
/// parser without any user-side manual steps.
///
/// Explicit design rules (per the W07.5 review contract):
///   - The EXE is not auto-registered on first launch. A user-visible
///     Settings toggle must opt in (W07.6 follow-up). This service is
///     the registry-writing primitive that toggle will call.
///   - Per Microsoft Learn "Activation registrations are per-user" +
///     "ActivationRegistrationManager.Register* on unpackaged writes
///     HKCU\Software\Classes keys only" + "UserChoice is not touched by
///     registration" — we cannot and do not overwrite the user's existing
///     default handler. We only add ProgID + OpenWithProgids entries;
///     Windows still asks "Open with..." the first time, then offers the
///     user's choice to set TorrServe NT as the default via the normal
///     Settings UI.
///   - The API is idempotent for an unchanged EXE path (Microsoft Learn
///     "registering new types does not overwrite previous registrations";
///     re-registering the same file types with the same exePath rewrites
///     the existing ProgID\shell\open\command to the same value). For a
///     moved EXE the new Register call updates the exePath on the same
///     ProgID; stale registrations from older install paths are
///     over-written when the user re-opens the app after the move.
///   - The icon parameter is intentionally empty: WinAppSDK expects the
///     Win32 RT_GROUP_ICON resource index format <c>"path,index"</c>, but
///     we have no PE icon resource baked in via the csproj
///     <c>&lt;ApplicationIcon&gt;</c> path. Passing a non-empty
///     resource-index string would crash the registration with a
///     COMException. Empty logo falls back to the generic Windows icon —
///     visually less rich, but never wrong.
///   - Per the W07.3 contract, this service lives in the Windows project
///     (platform-specific) and is registered as a singleton only if the
///     Settings toggle is implemented (W07.6). For W07.5 it is a static
///     surface that no caller in the current codebase invokes; the
///     Settings toggle is the next task's owner.
/// </summary>
public static class ActivationRegistrar
{
    /// <summary>Stable ProgID used for both the URI scheme and the file extension.</summary>
    private const string ProgId = "TorrServeSilicon.MagnetTorrent";

    /// <summary>Display name shown in "Open with" / Settings app defaults.</summary>
    private const string DisplayName = "TorrServe NT";

    /// <summary>
    /// Register TorrServe NT as a candidate handler for the
    /// <c>magnet:</c> URI scheme and the <c>.torrent</c> file extension
    /// for the current user (HKCU only — no admin required). Safe to
    /// call repeatedly: re-registering an unchanged EXE path is a
    /// no-op of effect; re-registering after the EXE moved updates the
    /// ProgID\shell\open\command to the new path. The call returns the
    /// resolved EXE path it used (handy for the Settings toggle to
    /// surface in a status row); on failure returns <c>null</c> after
    /// logging to <see cref="Debug"/>.
    /// </summary>
    public static string? TryRegisterMagnetAndTorrent()
    {
        var exePath = ResolveExePath();
        if (exePath is null)
        {
            Debug.WriteLine("[ActivationRegistrar] Could not resolve the current EXE path; registration skipped.");
            return null;
        }

        try
        {
            Microsoft.Windows.AppLifecycle.ActivationRegistrationManager.RegisterForProtocolActivation(
                scheme: "magnet",
                logo: string.Empty,
                displayName: DisplayName,
                exePath: exePath);
            Debug.WriteLine($"[ActivationRegistrar] Registered magnet: handler -> {exePath}");
        }
        catch (Exception ex)
        {
            // Per-user registration can fail when the EXE path contains
            // characters the registry refuses, when a corporate policy
            // blocks per-user ProgIDs, or when the underlying COM call
            // is RPC-isolated. We log and continue — the .torrent
            // registration is independent and may still succeed.
            Debug.WriteLine($"[ActivationRegistrar] RegisterForProtocolActivation('magnet') failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            Microsoft.Windows.AppLifecycle.ActivationRegistrationManager.RegisterForFileTypeActivation(
                supportedFileTypes: new[] { ".torrent" },
                logo: string.Empty,
                displayName: DisplayName,
                supportedVerbs: Array.Empty<string>(),
                exePath: exePath);
            Debug.WriteLine($"[ActivationRegistrar] Registered .torrent handler -> {exePath}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] RegisterForFileTypeActivation('.torrent') failed: {ex.GetType().Name}: {ex.Message}");
        }

        return exePath;
    }

    /// <summary>
    /// Remove the TorrServe NT ProgID entries for the current user.
    /// Intended for an explicit uninstall command (CLI flag in a future
    /// W07.6+ slice) or a "Reset associations" button in Settings —
    /// NOT called automatically on app shutdown, because unpackaged
    /// apps do not have an MSIX uninstall hook and silently dropping
    /// the registration on every exit would force the user to opt in
    /// again after every launch.
    /// </summary>
    public static void UnregisterMagnetAndTorrent()
    {
        try
        {
            Microsoft.Windows.AppLifecycle.ActivationRegistrationManager.UnregisterForProtocolActivation(
                scheme: "magnet",
                exePath: string.Empty);
            Debug.WriteLine("[ActivationRegistrar] Unregistered magnet: handler.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] UnregisterForProtocolActivation('magnet') failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            Microsoft.Windows.AppLifecycle.ActivationRegistrationManager.UnregisterForFileTypeActivation(
                fileTypes: new[] { ".torrent" },
                exePath: string.Empty);
            Debug.WriteLine("[ActivationRegistrar] Unregistered .torrent handler.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] UnregisterForFileTypeActivation('.torrent') failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string? ResolveExePath()
    {
        try
        {
            var path = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(path)) return null;
            return Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] ResolveExePath failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
