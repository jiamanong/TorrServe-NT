using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Windows.Services;

public enum TorrServerDowngradeRejection
{
    None,
    MissingExecutable,
    InstalledVersionUnavailable,
    MissingTarget,
    TargetNotInAvailableList,
    InvalidTargetVersion,
    TagVersionMismatch,
    TargetNotOlder,
    SelectionChanged,
}

public enum TorrServerDowngradeStep
{
    ValidateTarget,
    DownloadAndVerify,
    RetainPrevious,
    StopServer,
    ApplyBinary,
    StartAndHealthCheck,
    RestorePreviousOnFailure,
    Complete,
}

public enum TorrServerDowngradeStatus
{
    Simulated,
    Installed,
    Cancelled,
    Rejected,
    Failed,
}

public sealed record TorrServerDowngradePlan(
    bool IsValid,
    TorrServerDowngradeRejection Rejection,
    string? InstalledVersion,
    string? TargetVersion,
    IReadOnlyList<TorrServerDowngradeStep> Steps,
    bool Simulated);

public sealed record TorrServerDowngradeOutcome(
    TorrServerDowngradeStatus Status,
    bool Simulated,
    string? InstalledVersion,
    string? TargetVersion,
    TorrServerDowngradeRejection Rejection,
    IReadOnlyList<TorrServerDowngradeStep> Steps,
    string? Error,
    string? InstalledExecutablePath);

/// <summary>
/// PM-023: pure target validation and plan construction, separated from
/// download/apply. A downgrade is accepted only for a stable older release
/// present in the discovery list whose tag and display version agree.
/// </summary>
public static class TorrServerDowngradePlanner
{
    public static TorrServerDowngradePlan CreatePlan(
        string? installedVersionText,
        TorrServerDowngradeRelease? target,
        IReadOnlyList<TorrServerDowngradeRelease>? availableReleases,
        bool simulated,
        bool serverRunning)
    {
        var installed = TorrServerVersion.Parse(installedVersionText);
        if (installed is null)
            return Invalid(installed, target, TorrServerDowngradeRejection.InstalledVersionUnavailable, simulated, serverRunning);

        if (target is null)
            return Invalid(installed, null, TorrServerDowngradeRejection.MissingTarget, simulated, serverRunning);

        if (availableReleases is null || !availableReleases.Any(item =>
                string.Equals(item.TagName, target.TagName, StringComparison.Ordinal)
                && string.Equals(item.Version, target.Version, StringComparison.Ordinal)))
        {
            return Invalid(installed, target, TorrServerDowngradeRejection.TargetNotInAvailableList, simulated, serverRunning);
        }

        var targetVersion = TorrServerVersion.Parse(target.Version);
        var tagVersion = TorrServerVersion.Parse(target.TagName);
        if (targetVersion is null || tagVersion is null)
            return Invalid(installed, target, TorrServerDowngradeRejection.InvalidTargetVersion, simulated, serverRunning);

        if (!tagVersion.Equals(targetVersion))
            return Invalid(installed, target, TorrServerDowngradeRejection.TagVersionMismatch, simulated, serverRunning);

        if (targetVersion.CompareTo(installed) >= 0)
            return Invalid(installed, target, TorrServerDowngradeRejection.TargetNotOlder, simulated, serverRunning);

        return new TorrServerDowngradePlan(
            true,
            TorrServerDowngradeRejection.None,
            installed.DisplayName,
            targetVersion.DisplayName,
            BuildSteps(serverRunning),
            simulated);
    }

    public static IReadOnlyList<TorrServerDowngradeStep> BuildSteps(bool serverRunning)
    {
        var steps = new List<TorrServerDowngradeStep>
        {
            TorrServerDowngradeStep.ValidateTarget,
            TorrServerDowngradeStep.DownloadAndVerify,
            TorrServerDowngradeStep.RetainPrevious,
        };
        if (serverRunning) steps.Add(TorrServerDowngradeStep.StopServer);
        steps.Add(TorrServerDowngradeStep.ApplyBinary);
        if (serverRunning) steps.Add(TorrServerDowngradeStep.StartAndHealthCheck);
        steps.Add(TorrServerDowngradeStep.RestorePreviousOnFailure);
        steps.Add(TorrServerDowngradeStep.Complete);
        return steps;
    }

    private static TorrServerDowngradePlan Invalid(
        TorrServerVersion? installed,
        TorrServerDowngradeRelease? target,
        TorrServerDowngradeRejection rejection,
        bool simulated,
        bool serverRunning)
        => new(
            false,
            rejection,
            installed?.DisplayName,
            target?.Version,
            BuildSteps(serverRunning),
            simulated);
}

/// <summary>
/// PM-023: executes a validated downgrade through the existing hardened
/// download path and <see cref="TorrServerUpdateCoordinator"/> install/rollback
/// flow. In simulated test mode it validates and reports the plan only; no
/// binary, process, version or setting is touched.
/// </summary>
public sealed class TorrServerDowngradeController
{
    private readonly ITorrServerBinaryManager _binaryManager;
    private readonly ITorrServerProcessController _processController;
    private readonly ITorrServerClient _client;
    private readonly IAppSettingsStore _store;
    private readonly IBackendLogger _logger;
    private readonly TimeSpan? _readinessTimeout;

    public TorrServerDowngradeController(
        ITorrServerBinaryManager binaryManager,
        ITorrServerProcessController processController,
        ITorrServerClient client,
        IAppSettingsStore store,
        IBackendLogger? logger = null,
        TimeSpan? readinessTimeout = null)
    {
        _binaryManager = binaryManager;
        _processController = processController;
        _client = client;
        _store = store;
        _logger = logger ?? NullBackendLogger.Instance;
        _readinessTimeout = readinessTimeout;
    }

    public async Task<TorrServerDowngradeOutcome> ExecuteAsync(
        string installedExecutablePath,
        TorrServerDowngradeRelease target,
        IReadOnlyList<TorrServerDowngradeRelease> availableReleases,
        bool simulated,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var mode = simulated ? "simulated" : "real";
        if (string.IsNullOrWhiteSpace(installedExecutablePath) || !File.Exists(installedExecutablePath))
        {
            _logger.Warning("TorrServerDowngrade", $"mode={mode} rejected reason=missing_executable");
            return Rejected(TorrServerDowngradeRejection.MissingExecutable, null, target, simulated);
        }

        TorrServerVersion? installed;
        try
        {
            installed = await _binaryManager.GetInstalledVersionAsync(installedExecutablePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.Information("TorrServerDowngrade", $"mode={mode} result=cancelled phase=probe");
            return Cancelled(installedVersion: null, target, simulated);
        }
        catch (Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"mode={mode} result=failed phase=probe error={ex.GetType().Name}");
            return Failed(null, target, ex.Message, simulated);
        }

        var plan = TorrServerDowngradePlanner.CreatePlan(
            installed?.DisplayName, target, availableReleases, simulated, _processController.IsRunning);
        if (!plan.IsValid)
        {
            _logger.Warning("TorrServerDowngrade", $"mode={mode} rejected reason={plan.Rejection}");
            return new TorrServerDowngradeOutcome(
                TorrServerDowngradeStatus.Rejected,
                simulated,
                plan.InstalledVersion,
                plan.TargetVersion,
                plan.Rejection,
                plan.Steps,
                null,
                null);
        }

        if (simulated)
        {
            _logger.Information(
                "TorrServerDowngrade",
                $"mode=simulated test_mode=true installed={plan.InstalledVersion} target={plan.TargetVersion} steps={plan.Steps.Count} changes=none");
            return new TorrServerDowngradeOutcome(
                TorrServerDowngradeStatus.Simulated,
                true,
                plan.InstalledVersion,
                plan.TargetVersion,
                TorrServerDowngradeRejection.None,
                plan.Steps,
                null,
                null);
        }

        string downloadedPath;
        try
        {
            _logger.Information("TorrServerDowngrade", $"mode=real installed={plan.InstalledVersion} target={plan.TargetVersion} phase=download");
            downloadedPath = await _binaryManager
                .DownloadVersionAsync(target.TagName, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.Information("TorrServerDowngrade", "mode=real result=cancelled phase=download");
            return Cancelled(plan.InstalledVersion, target, simulated);
        }
        catch (Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"mode=real result=failed phase=download error={ex.GetType().Name}");
            return Failed(plan.InstalledVersion, target, ex.Message, simulated);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            _logger.Information("TorrServerDowngrade", "mode=real result=cancelled phase=before_apply");
            return Cancelled(plan.InstalledVersion, target, simulated);
        }

        string? currentPath;
        try
        {
            currentPath = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Cancelled(plan.InstalledVersion, target, simulated);
        }
        catch (Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"mode=real result=failed phase=verify_selection error={ex.GetType().Name}");
            return Failed(plan.InstalledVersion, target, ex.Message, simulated);
        }

        // The user may have picked another binary while the download ran.
        // Abort before touching the process or persisted selection.
        if (!SamePath(currentPath, installedExecutablePath))
        {
            _logger.Warning("TorrServerDowngrade", "mode=real result=rejected reason=selection_changed phase=before_apply");
            return new TorrServerDowngradeOutcome(
                TorrServerDowngradeStatus.Rejected,
                false,
                plan.InstalledVersion,
                plan.TargetVersion,
                TorrServerDowngradeRejection.SelectionChanged,
                plan.Steps,
                null,
                null);
        }

        var serverWasRunning = _processController.IsRunning;
        try
        {
            var coordinator = new TorrServerUpdateCoordinator(_processController, _client, _readinessTimeout);
            await coordinator
                .InstallAsync(downloadedPath, installedExecutablePath, serverWasRunning, _ => { }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Coordinator restores the previous binary before surfacing any
            // start failure; a cancellation before it started leaves the
            // persisted selection untouched.
            _logger.Information("TorrServerDowngrade", "mode=real result=cancelled phase=install");
            return Cancelled(plan.InstalledVersion, target, simulated);
        }
        catch (Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"mode=real result=failed phase=install error={ex.GetType().Name}");
            return Failed(plan.InstalledVersion, target, ex.Message, simulated);
        }

        try
        {
            // Persist only after a successful start + health check. A crash
            // before this point leaves the previous path selected on restart.
            await TorrServe.Windows.Settings.TorrServerBinarySettings
                .SetAsync(_store, downloadedPath, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"mode=real result=failed phase=persist error={ex.GetType().Name}");
            return Failed(plan.InstalledVersion, target, ex.Message, simulated);
        }

        _logger.Information(
            "TorrServerDowngrade",
            $"mode=real result=installed installed={plan.InstalledVersion} target={plan.TargetVersion} server_restarted={serverWasRunning}");
        return new TorrServerDowngradeOutcome(
            TorrServerDowngradeStatus.Installed,
            false,
            plan.InstalledVersion,
            plan.TargetVersion,
            TorrServerDowngradeRejection.None,
            plan.Steps,
            null,
            downloadedPath);
    }

    private static TorrServerDowngradeOutcome Rejected(
        TorrServerDowngradeRejection rejection,
        string? installedVersion,
        TorrServerDowngradeRelease? target,
        bool simulated)
        => new(
            TorrServerDowngradeStatus.Rejected,
            simulated,
            installedVersion,
            target?.Version,
            rejection,
            TorrServerDowngradePlanner.BuildSteps(serverRunning: false),
            null,
            null);

    private static TorrServerDowngradeOutcome Cancelled(
        string? installedVersion,
        TorrServerDowngradeRelease? target,
        bool simulated)
        => new(
            TorrServerDowngradeStatus.Cancelled,
            simulated,
            installedVersion,
            target?.Version,
            TorrServerDowngradeRejection.None,
            TorrServerDowngradePlanner.BuildSteps(serverRunning: false),
            null,
            null);

    private static TorrServerDowngradeOutcome Failed(
        string? installedVersion,
        TorrServerDowngradeRelease? target,
        string? error,
        bool simulated)
        => new(
            TorrServerDowngradeStatus.Failed,
            simulated,
            installedVersion,
            target?.Version,
            TorrServerDowngradeRejection.None,
            TorrServerDowngradePlanner.BuildSteps(serverRunning: false),
            error,
            null);

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(left.Trim().Trim('"')),
                Path.GetFullPath(right.Trim().Trim('"')),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
