using System;
using System.Diagnostics;

namespace TorrServe.Windows.Services;

/// <summary>
/// PM-105 / PM-110: result of one uninstall-cleanup pass. StartupEntryRemoved
/// reports an actual removal; Completed is false when an entry with an owned
/// name could not be removed because ownership could not be proven.
/// </summary>
public sealed record IntegrationCleanupResult(
    bool StartupEntryRemoved,
    bool HandlerEntriesClean,
    bool Completed);

/// <summary>
/// PM-105 / PM-110: explicit uninstall cleanup entry point
/// (<c>--cleanup-integration</c> and the Settings action). It orchestrates the
/// existing ownership-checked primitives only: StartupRegistration.Disable and
/// ActivationRegistrar.UnregisterMagnetAndTorrent never touch foreign values,
/// Beta 1/2/3 identifiers or Windows UserChoice, and this type never deletes
/// user data under the Clean Break storage root.
/// </summary>
public static class IntegrationCleanup
{
    public const string CommandLineSwitch = "--cleanup-integration";

    public static IntegrationCleanupResult Run()
        => RunCore(
            StartupRegistration.IsEnabled,
            StartupRegistration.Disable,
            ActivationRegistrar.UnregisterMagnetAndTorrent);

    internal static IntegrationCleanupResult RunCore(
        Func<bool> readStartupEnabled,
        Func<bool> disableStartup,
        Func<bool> unregisterHandler)
    {
        var startupWasEnabled = readStartupEnabled();
        var startupClean = disableStartup();
        var handlerClean = unregisterHandler();
        var startupRemoved = startupWasEnabled && startupClean;
        var completed = startupClean && handlerClean;
        Debug.WriteLine(
            $"[IntegrationCleanup] completed={completed} startupRemoved={startupRemoved} handlerClean={handlerClean}");
        return new IntegrationCleanupResult(startupRemoved, handlerClean, completed);
    }

    /// <summary>
    /// Runs the cleanup mode when the command line requests it. Returns false
    /// for normal launches so Program.Main continues to composition.
    /// </summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (!IsRequested(args)) return false;
        try
        {
            var result = Run();
            exitCode = result.Completed ? 0 : 1;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[IntegrationCleanup] failed: {ex.GetType().Name}: {ex.Message}");
            exitCode = 1;
        }
        return true;
    }

    internal static bool IsRequested(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, CommandLineSwitch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
