using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using TorrServe.Core;

namespace TorrServe.Windows.Services;

/// <summary>
/// Launch-at-sign-in for the unpackaged EXE via the per-user Run key
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>. Windows
/// counterpart of macOS <c>LaunchAtLoginController</c>, which writes
/// <c>~/Library/LaunchAgents/&lt;label&gt;.plist</c>; on both platforms the OS
/// entry - not a settings file - is the source of truth, so
/// <see cref="IsEnabled"/> reads the registry rather than our settings store.
/// Per-user only, no elevation, and reversible through <see cref="Disable"/>.
/// Nothing here runs unless the user flips the Settings toggle.
/// Every read/write/delete is scoped to the Beta 4 Run value and checks that
/// an existing command points to the current TorrServe NT executable; foreign
/// and legacy values are preserved.
/// </summary>
public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        try
        {
            var exePath = ResolveExecutablePath();
            if (exePath is null) return false;
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppIdentity.StartupValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is string command
                && IntegrationOwnership.IsOwnedCommand(command, exePath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] IsEnabled failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Writes the current EXE path. Re-enabling after an in-place update
    /// rewrites the owned value; an existing foreign or malformed value under
    /// the same name is preserved and the operation returns false.
    /// </summary>
    public static bool Enable()
    {
        try
        {
            var exePath = ResolveExecutablePath();
            if (exePath is null)
            {
                Debug.WriteLine("[StartupRegistration] Could not resolve the current EXE path; startup entry skipped.");
                return false;
            }

            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;
            var existing = key.GetValue(AppIdentity.StartupValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (existing is not null
                && (existing is not string existingCommand || !IntegrationOwnership.IsOwnedCommand(existingCommand, exePath)))
            {
                Debug.WriteLine("[StartupRegistration] Existing startup value is not owned by TorrServe NT; preserving it.");
                return false;
            }

            key.SetValue(
                AppIdentity.StartupValueName,
                IntegrationOwnership.FormatRunCommand(exePath),
                RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] Enable failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public static bool Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return true;
            var existing = key.GetValue(AppIdentity.StartupValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (existing is null) return true;

            var exePath = ResolveExecutablePath();
            if (existing is not string command
                || exePath is null
                || !IntegrationOwnership.IsOwnedCommand(command, exePath))
            {
                Debug.WriteLine("[StartupRegistration] Startup value ownership could not be proven; preserving it.");
                return false;
            }

            key.DeleteValue(AppIdentity.StartupValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] Disable failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static string? ResolveExecutablePath()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return null;
            return Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] ResolveExecutablePath failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
