using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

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
/// </summary>
public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>
    /// Same identifier the single-instance gate uses
    /// (App.xaml.cs <c>FindOrRegisterForKey("TorrServeSilicon")</c>), so a
    /// startup launch joins the running instance instead of opening a second
    /// window.
    /// </summary>
    private const string ValueName = "TorrServeSilicon";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] IsEnabled failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Writes the current EXE path. Re-enabling after the app moved rewrites
    /// the value, which is what the user expects from flipping the toggle off
    /// and on again.
    /// </summary>
    public static bool Enable()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                Debug.WriteLine("[StartupRegistration] Environment.ProcessPath is empty; startup entry skipped.");
                return false;
            }

            // The shell parses the Run value as a command line with no working
            // directory, so an unquoted path containing spaces would be split.
            var command = "\"" + Path.GetFullPath(exePath) + "\"";
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;
            key.SetValue(ValueName, command, RegistryValueKind.String);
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
            // A missing value means the desired state already holds.
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] Disable failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
