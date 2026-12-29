using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using TorrServe.Core;

namespace TorrServe.Windows.Services;

/// <summary>
/// W07.5 / Beta 4: opt-in per-user registration of the unpackaged TorrServe NT
/// executable for <c>magnet:</c> and <c>.torrent</c> using the owned Beta 4
/// ProgID <c>TorrServeNT.MagnetTorrent</c>.
///
/// Beta 4 writes only HKCU entries under its own ProgID/capabilities namespace.
/// It never edits <c>UserChoice</c>, the existing default handler of a scheme
/// or extension, foreign applications, or legacy Beta 3 identifiers. The
/// WinAppSDK <c>ActivationRegistrationManager</c> API is intentionally not
/// used here: it derives a hidden ProgID from the executable path, which can
/// collide with entries left by Beta 3 at the same path and cannot carry the
/// owner-approved ProgID.
/// </summary>
public static class ActivationRegistrar
{
    private const string ClassesPath = @"Software\Classes";
    private const string ProgIdPath = ClassesPath + "\\" + AppIdentity.ProgId;
    private const string MagnetPath = ClassesPath + @"\magnet";
    private const string TorrentPath = ClassesPath + @"\.torrent";
    private const string CapabilitiesPath = @"Software\" + AppIdentity.Identifier + @"\Capabilities";
    private const string RegisteredApplicationsPath = @"Software\RegisteredApplications";
    private const string ApplicationNameValue = "ApplicationName";
    private const string ApplicationDescriptionValue = "ApplicationDescription";
    private const string ApplicationDescription = "Open magnet links and .torrent files with TorrServe NT";
    private const string ProgIdDescription = "TorrServe NT magnet and torrent handler";
    private const string UrlProtocolValue = "URL Protocol";
    private const string CommandSubKey = @"shell\open\command";

    /// <summary>
    /// Register TorrServe NT as a candidate handler for <c>magnet:</c> and
    /// <c>.torrent</c> for the current user. Returns the resolved executable
    /// path on success; returns <c>null</c> if the path cannot be resolved,
    /// an existing ProgID belongs to another target, or a write fails.
    /// </summary>
    public static string? TryRegisterMagnetAndTorrent()
    {
        var exePath = ResolveExePath();
        if (exePath is null)
        {
            Debug.WriteLine("[ActivationRegistrar] Could not resolve the current EXE path; registration skipped.");
            return null;
        }

        if (!TryWriteProgId(exePath)) return null;

        var magnetOk = TryRegisterProtocolAssociation("magnet");
        var torrentOk = TryRegisterFileAssociation(".torrent");
        var capabilitiesOk = TryWriteCapabilities();
        return magnetOk && torrentOk && capabilitiesOk ? exePath : null;
    }

    /// <summary>
    /// Remove only Beta 4-owned integration entries. Returns <c>false</c> when
    /// any entry with an owned name could not be removed because ownership
    /// could not be proven or because the registry write failed.
    /// </summary>
    public static bool UnregisterMagnetAndTorrent()
    {
        var exePath = ResolveExePath();
        var removed = true;
        removed &= TryRemoveOpenWithValue(MagnetPath);
        removed &= TryRemoveOpenWithValue(TorrentPath);
        removed &= TryRemoveCapabilities();
        removed &= TryRemoveRegisteredApplication();
        removed &= TryRemoveProgId(exePath);
        return removed;
    }

    private static bool TryWriteProgId(string exePath)
    {
        try
        {
            using var existing = Registry.CurrentUser.OpenSubKey(ProgIdPath, writable: false);
            if (existing is not null)
            {
                using var existingCommandKey = existing.OpenSubKey(CommandSubKey, writable: false);
                var existingCommand = existingCommandKey?.GetValue(null) as string;
                if (string.IsNullOrWhiteSpace(existingCommand)
                    || !IntegrationOwnership.IsOwnedCommand(existingCommand, exePath))
                {
                    Debug.WriteLine("[ActivationRegistrar] Existing Beta 4 ProgID is not owned by this executable; preserving it.");
                    return false;
                }
            }

            using var progIdKey = Registry.CurrentUser.CreateSubKey(ProgIdPath, writable: true);
            if (progIdKey is null) return false;
            progIdKey.SetValue(null, ProgIdDescription, RegistryValueKind.String);

            using var applicationKey = progIdKey.CreateSubKey("Application", writable: true);
            if (applicationKey is null) return false;
            applicationKey.SetValue(ApplicationNameValue, AppIdentity.ProductName, RegistryValueKind.String);

            using var commandKey = progIdKey.CreateSubKey(CommandSubKey, writable: true);
            if (commandKey is null) return false;
            commandKey.SetValue(null, IntegrationOwnership.FormatShellOpenCommand(exePath), RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Write ProgID failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryRegisterProtocolAssociation(string scheme)
    {
        try
        {
            var schemePath = ClassesPath + "\\" + scheme;
            var exists = false;
            using (var existing = Registry.CurrentUser.OpenSubKey(schemePath, writable: false))
            {
                exists = existing is not null;
                if (existing is not null
                    && existing.GetValue(UrlProtocolValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is null)
                {
                    Debug.WriteLine($"[ActivationRegistrar] Existing '{scheme}' key is not a URL protocol; preserving it.");
                    return false;
                }
            }

            if (!exists)
            {
                using var schemeKey = Registry.CurrentUser.CreateSubKey(schemePath, writable: true);
                if (schemeKey is null) return false;
                schemeKey.SetValue(null, "URL:" + scheme, RegistryValueKind.String);
                schemeKey.SetValue(UrlProtocolValue, string.Empty, RegistryValueKind.String);
            }

            using var openWithKey = Registry.CurrentUser.CreateSubKey(schemePath + @"\OpenWithProgids", writable: true);
            if (openWithKey is null) return false;
            return TrySetOwnedValue(openWithKey, AppIdentity.ProgId, string.Empty);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Register scheme '{scheme}' failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryRegisterFileAssociation(string extension)
    {
        try
        {
            using var openWithKey = Registry.CurrentUser.CreateSubKey(
                ClassesPath + "\\" + extension + @"\OpenWithProgids", writable: true);
            if (openWithKey is null) return false;
            return TrySetOwnedValue(openWithKey, AppIdentity.ProgId, string.Empty);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Register file type '{extension}' failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryWriteCapabilities()
    {
        try
        {
            using var capabilitiesKey = Registry.CurrentUser.CreateSubKey(CapabilitiesPath, writable: true);
            if (capabilitiesKey is null) return false;
            capabilitiesKey.SetValue(ApplicationNameValue, AppIdentity.ProductName, RegistryValueKind.String);
            capabilitiesKey.SetValue(ApplicationDescriptionValue, ApplicationDescription, RegistryValueKind.String);

            using var urlKey = capabilitiesKey.CreateSubKey("URLAssociations", writable: true);
            if (urlKey is null || !TrySetOwnedValue(urlKey, "magnet", AppIdentity.ProgId)) return false;

            using var fileKey = capabilitiesKey.CreateSubKey("FileAssociations", writable: true);
            if (fileKey is null || !TrySetOwnedValue(fileKey, ".torrent", AppIdentity.ProgId)) return false;

            using var registeredKey = Registry.CurrentUser.CreateSubKey(RegisteredApplicationsPath, writable: true);
            if (registeredKey is null) return false;
            return TrySetOwnedValue(registeredKey, AppIdentity.Identifier, CapabilitiesPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Write capabilities failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TrySetOwnedValue(RegistryKey key, string name, string value)
    {
        var existing = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (existing is not null
            && (existing is not string existingString
                || !string.Equals(existingString, value, StringComparison.OrdinalIgnoreCase)))
        {
            Debug.WriteLine($"[ActivationRegistrar] Existing registry value '{name}' is not owned by TorrServe NT; preserving it.");
            return false;
        }
        key.SetValue(name, value, RegistryValueKind.String);
        return true;
    }

    private static bool TryRemoveOpenWithValue(string associationPath)
    {
        try
        {
            var openWithPath = associationPath + @"\OpenWithProgids";
            using var openWithKey = Registry.CurrentUser.OpenSubKey(openWithPath, writable: true);
            if (openWithKey is null) return true;
            var existing = openWithKey.GetValue(AppIdentity.ProgId, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (existing is null) return true;
            if (existing is string value && value.Length == 0)
            {
                openWithKey.DeleteValue(AppIdentity.ProgId, throwOnMissingValue: false);
                return true;
            }
            Debug.WriteLine($"[ActivationRegistrar] OpenWithProgids value '{AppIdentity.ProgId}' has unexpected data; preserving it.");
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Remove OpenWithProgids failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryRemoveCapabilities()
    {
        try
        {
            var rootPath = @"Software\" + AppIdentity.Identifier;
            var removed = true;
            var rootExists = false;
            using (var rootKey = Registry.CurrentUser.OpenSubKey(rootPath, writable: true))
            {
                if (rootKey is null) return true;
                rootExists = true;
                using (var capabilitiesKey = rootKey.OpenSubKey("Capabilities", writable: true))
                {
                    if (capabilitiesKey is not null)
                    {
                        removed &= TryDeleteOwnedValue(capabilitiesKey, ApplicationNameValue, AppIdentity.ProductName);
                        removed &= TryDeleteOwnedValue(capabilitiesKey, ApplicationDescriptionValue, ApplicationDescription);

                        using (var urlKey = capabilitiesKey.OpenSubKey("URLAssociations", writable: true))
                        {
                            if (urlKey is not null)
                            {
                                removed &= TryDeleteOwnedValue(urlKey, "magnet", AppIdentity.ProgId);
                            }
                        }
                        TryDeleteSubKeyIfEmpty(capabilitiesKey, "URLAssociations");

                        using (var fileKey = capabilitiesKey.OpenSubKey("FileAssociations", writable: true))
                        {
                            if (fileKey is not null)
                            {
                                removed &= TryDeleteOwnedValue(fileKey, ".torrent", AppIdentity.ProgId);
                            }
                        }
                        TryDeleteSubKeyIfEmpty(capabilitiesKey, "FileAssociations");
                    }
                }
                TryDeleteSubKeyIfEmpty(rootKey, "Capabilities");
            }
            if (rootExists) TryDeleteKeyIfEmpty(rootPath);
            return removed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Remove capabilities failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryRemoveRegisteredApplication()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegisteredApplicationsPath, writable: true);
            if (key is null) return true;
            return TryDeleteOwnedValue(key, AppIdentity.Identifier, CapabilitiesPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Remove RegisteredApplications failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryRemoveProgId(string? exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ProgIdPath, writable: false);
            if (key is null) return true;
            using var commandKey = key.OpenSubKey(CommandSubKey, writable: false);
            var command = commandKey?.GetValue(null) as string;
            if (exePath is null
                || string.IsNullOrWhiteSpace(command)
                || !IntegrationOwnership.IsOwnedCommand(command, exePath))
            {
                Debug.WriteLine("[ActivationRegistrar] Beta 4 ProgID ownership could not be proven; preserving it.");
                return false;
            }

            Registry.CurrentUser.DeleteSubKeyTree(ProgIdPath, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Remove ProgID failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryDeleteOwnedValue(RegistryKey key, string name, string expectedValue)
    {
        var existing = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (existing is null) return true;
        if (existing is string value && string.Equals(value, expectedValue, StringComparison.OrdinalIgnoreCase))
        {
            key.DeleteValue(name, throwOnMissingValue: false);
            return true;
        }
        Debug.WriteLine($"[ActivationRegistrar] Registry value '{name}' is not owned by TorrServe NT; preserving it.");
        return false;
    }

    private static void TryDeleteSubKeyIfEmpty(RegistryKey parent, string subKeyName)
    {
        try
        {
            using var child = parent.OpenSubKey(subKeyName, writable: false);
            if (child is null) return;
            if (child.SubKeyCount == 0 && child.ValueCount == 0)
            {
                child.Dispose();
                parent.DeleteSubKey(subKeyName, throwOnMissingSubKey: false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Cleanup of empty subkey '{subKeyName}' skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TryDeleteKeyIfEmpty(string path)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
            if (key is null) return;
            if (key.SubKeyCount != 0 || key.ValueCount != 0) return;
            key.Dispose();
            Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ActivationRegistrar] Cleanup of empty key skipped: {ex.GetType().Name}: {ex.Message}");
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
