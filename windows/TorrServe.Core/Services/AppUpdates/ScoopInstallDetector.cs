using System;
using System.Collections.Generic;
using System.IO;

namespace TorrServe.Core.Services.AppUpdates;

/// <summary>
/// Detects a Scoop-managed installation. Self-update must never replace files
/// under Scoop's apps directory; Scoop owns those updates via `scoop update`.
/// </summary>
public static class ScoopInstallDetector
{
    public static bool IsScoopManaged(string? installDirectory, Func<string, string?>? getEnvironmentVariable = null)
    {
        if (string.IsNullOrWhiteSpace(installDirectory)) return false;
        string full;
        try { full = Path.GetFullPath(installDirectory); }
        catch (Exception) { return false; }
        var normalized = full.Replace('/', '\\').TrimEnd('\\');
        if (normalized.Contains(@"\scoop\apps\", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(@"\scoop\apps", StringComparison.OrdinalIgnoreCase))
            return true;

        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        foreach (var variable in new[] { "SCOOP", "SCOOP_GLOBAL" })
        {
            var root = getEnv(variable);
            if (string.IsNullOrWhiteSpace(root)) continue;
            string rootFull;
            try { rootFull = Path.GetFullPath(root).Replace('/', '\\').TrimEnd('\\'); }
            catch (Exception) { continue; }
            var apps = Path.Combine(rootFull, "apps");
            if (normalized.StartsWith(apps + "\\", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, apps, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
