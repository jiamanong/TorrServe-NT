using System.Net.Http;

namespace TorrServe.Windows.Services;

public sealed class TorrServerUpdateCoordinator
{
    private readonly ITorrServerProcessController _processManager;
    private readonly TorrServe.Core.Abstractions.ITorrServerClient _server;
    private readonly TimeSpan _readinessTimeout;

    public TorrServerUpdateCoordinator(
        ITorrServerProcessController processManager,
        TorrServe.Core.Abstractions.ITorrServerClient server,
        TimeSpan? readinessTimeout = null)
    {
        _processManager = processManager;
        _server = server;
        _readinessTimeout = readinessTimeout ?? TimeSpan.FromSeconds(12);
    }

    public async Task InstallAsync(
        string updatedExecutablePath,
        string previousExecutablePath,
        bool serverWasRunning,
        Action<string> selectExecutable,
        CancellationToken cancellationToken = default)
    {
        if (!serverWasRunning)
        {
            selectExecutable(updatedExecutablePath);
            return;
        }

        await _processManager.StopAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        selectExecutable(updatedExecutablePath);
        try
        {
            await StartAndWaitForReadinessAsync(updatedExecutablePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception updateError)
        {
            await _processManager.StopAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
            selectExecutable(previousExecutablePath);
            try
            {
                await StartAndWaitForReadinessAsync(previousExecutablePath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception restoreError)
            {
                throw new InvalidOperationException(
                    Localization.Loc.Format("Update.Coordinator.RestoreFailed", "The new TorrServer version failed: {0} The previous version was selected but could not be restored: {1}", updateError.Message, restoreError.Message),
                    new AggregateException(updateError, restoreError));
            }

            throw new InvalidOperationException(
                Localization.Loc.Format("Update.Coordinator.StartFailed", "The new TorrServer version failed to start. The previous version was restored: {0}", updateError.Message),
                updateError);
        }
    }

    private async Task StartAndWaitForReadinessAsync(string executablePath, CancellationToken cancellationToken)
    {
        _processManager.Start(executablePath);
        var processId = _processManager.ProcessId
            ?? throw new InvalidOperationException(Localization.Loc.Get("Update.Coordinator.NotRunning", "TorrServer did not remain running after start."));
        var deadline = DateTimeOffset.UtcNow + _readinessTimeout;
        Exception? lastError = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_processManager.IsRunning || _processManager.ProcessId != processId)
                throw new InvalidOperationException(Localization.Loc.Get("Update.Coordinator.ExitedDuringStartup", "TorrServer exited during startup."), lastError);
            try
            {
                await _server.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
                if (!_processManager.IsRunning || _processManager.ProcessId != processId)
                    throw new InvalidOperationException(Localization.Loc.Get("Update.Coordinator.ExitedDuringHealthCheck", "TorrServer exited during its health check."));
                return;
            }
            catch (HttpRequestException error)
            {
                lastError = error;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Treat idle/health-probe timeout as transient; keep retrying until the readiness deadline.
                lastError = new TimeoutException(Localization.Loc.Get("Update.Coordinator.HealthProbeTimedOut", "TorrServer health probe timed out before readiness."));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException(Localization.Loc.Get("Update.Coordinator.NoAnswer", "TorrServer did not answer the health check after starting."), lastError);
    }
}
