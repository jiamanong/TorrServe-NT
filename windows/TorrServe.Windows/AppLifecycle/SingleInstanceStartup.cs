using System;

namespace TorrServe.Windows.AppLifecycle;

/// <summary>
/// F-01: ordering contract for the single-instance gate. The gate runs before
/// any settings read/write, store construction or DI composition so a second
/// launch only redirects its activation payload to the primary process and
/// exits without touching shared state.
/// </summary>
internal static class SingleInstanceStartup
{
    /// <summary>
    /// Calls <paramref name="claimPrimaryKey"/> first. A secondary instance
    /// redirects its activation and terminates without invoking
    /// <paramref name="startup"/>; the primary instance runs
    /// <paramref name="startup"/> and returns true.
    /// </summary>
    internal static bool Run(
        Func<bool> claimPrimaryKey,
        Action redirectActivation,
        Action terminate,
        Action startup)
    {
        if (!claimPrimaryKey())
        {
            redirectActivation();
            terminate();
            return false;
        }

        startup();
        return true;
    }
}
