using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TorrServe.Windows.Services.AppUpdates;

/// <summary>
/// Cross-process lock for one updates directory. The exit helper holds it
/// while applying, waiting for launch confirmation and rolling back; startup
/// recovery only runs when it can take the same lock. A crashed owner leaves
/// the mutex abandoned, and WaitOne grants ownership with that exception.
/// </summary>
internal static class AppUpdateApplyLock
{
    public static IDisposable? TryAcquire(string updatesDirectory)
        => Acquire(updatesDirectory, TimeSpan.Zero);

    public static IDisposable? Acquire(string updatesDirectory, TimeSpan timeout)
    {
        var mutex = new Mutex(false, MutexName(updatesDirectory));
        var acquired = false;
        try
        {
            acquired = mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            // The previous helper or recovery process died while holding it.
            acquired = true;
        }
        if (!acquired)
        {
            mutex.Dispose();
            return null;
        }
        return new Lease(mutex);
    }

    private static string MutexName(string updatesDirectory)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesDirectory)).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "Local\\TorrServeNT.AppUpdate." + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    private sealed class Lease : IDisposable
    {
        private Mutex? _mutex;

        public Lease(Mutex mutex) => _mutex = mutex;

        public void Dispose()
        {
            var mutex = Interlocked.Exchange(ref _mutex, null);
            if (mutex is null) return;
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            mutex.Dispose();
        }
    }
}
