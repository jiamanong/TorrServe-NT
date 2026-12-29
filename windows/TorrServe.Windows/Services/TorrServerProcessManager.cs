using System.Diagnostics;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Windows.Services;

public enum TorrServerProcessStatus { Stopped, Running, Stopping, Failed }

public sealed record TorrServerProcessState(TorrServerProcessStatus Status, int? ProcessId = null, string? Error = null);

/// <summary>
/// PM-022/023: narrow process-lifecycle seam used by the update/downgrade
/// coordinator so the install/rollback flow can be unit-tested without
/// spawning real TorrServer binaries.
/// </summary>
public interface ITorrServerProcessController
{
    void Start(string executablePath);
    Task StopAsync(TimeSpan? gracefulWait = null, CancellationToken cancellationToken = default);
    bool IsRunning { get; }
    int? ProcessId { get; }
}

/// <summary>
/// Owns the TorrServer child process for the Windows port.
///
/// Stop semantics on Windows are not a 1:1 port of the Swift
/// <c>TorrServerProcessController</c>: the Go binary has no top-level
/// Win32 window (it is launched with <c>CreateNoWindow = true</c>), so
/// <see cref="Process.CloseMainWindow"/> posts to <c>IntPtr.Zero</c> and
/// returns <c>false</c> — it is a no-op for our child. TorrServer
/// <c>MatriX.150</c> on Windows also installs no signal handler in
/// <c>server/cmd/preconfig_win.go</c>, so <c>SIGTERM</c>/<c>SIGINT</c>
/// delivered by the OS are uncatchable by the child. The cross-platform
/// stop path is therefore <c>Kill(entireProcessTree: true)</c> after a
/// bounded grace wait. The grace period is purely passive: it gives the
/// child a window to self-exit (e.g. a debugger breakpoint, an OS
/// shutdown signal that TorrServer happens to react to). It does not
/// attempt a graceful shutdown by itself.
///
/// Ownership invariants:
///   - <c>_process</c> stays non-null whenever the managed wrapper still
///     references a potentially-live OS child. <see cref="Process.Dispose"/>
///     releases the wrapper but does NOT terminate the process (per
///     Microsoft Learn on <c>Process.Close</c>: "If the associated process
///     has not exited, this method does not cause it to exit."). On a
///     failed <c>Kill</c> + expired bounded wait the OS child is genuinely
///     alive; we MUST retain <c>_process</c> so that:
///       * <see cref="IsRunning"/> keeps returning true and
///         <see cref="ProcessId"/> keeps returning the captured PID;
///       * <see cref="Start"/> sees <c>_process is { HasExited: false }</c>
///         and refuses to spawn a duplicate TorrServer on port 8090 or the
///         shared BoltDB file;
///       * a repeated <see cref="StopAsync"/> call reuses the same
///         wrapper for another kill attempt.
///   - The ONLY legal paths that null <c>_process</c> are:
///       (a) <see cref="OnProcessExited"/> observes a confirmed exit and
///           cleans up — this publishes <see cref="TorrServerProcessStatus.Stopped"/>
///           or <see cref="TorrServerProcessStatus.Failed"/> based on the
///           OS exit code;
///       (b) the wrapper-level exit has been confirmed (HasExited == true)
///           inside <see cref="StopAsync"/>'s final lock AND no other
///           publisher already set <c>Failed</c>.
///   - When <c>StopAsync</c> cannot terminate the child, it publishes
///     <see cref="TorrServerProcessStatus.Failed"/> with the diagnostic
///     in <see cref="TorrServerProcessState.Error"/> and KEEPS <c>_process</c>.
///     <see cref="IsRunning"/> will read <c>true</c> on a wrapper whose
///     underlying child we can no longer influence — the consumer must
///     distinguish "process gone" (Status == Stopped) from "we gave up
///     but still hold the handle" (Status == Failed) via
///     <see cref="State"/>.
///   - Probing the wrapper state via <see cref="Process.HasExited"/>
///     follows .NET 8 semantics: only a clean boolean return is treated
///     as confirmed evidence. <see cref="InvalidOperationException"/>
///     ("No process is associated with this object" — i.e. the wrapper
///     has been disposed) and <see cref="System.ComponentModel.Win32Exception"/>
///     ("The exit code for the process could not be retrieved") are
///     both treated as <see cref="ProcessProbeOutcome.Unknown"/> via
///     <see cref="ProbeExit"/>; they do NOT prove the process exited.
///     Only <see cref="OnProcessExited"/> or a wrapper-level
///     <c>HasExited == true</c> can publish <see cref="TorrServerProcessStatus.Stopped"/>
///     and null <c>_process</c>.
///
/// Future improvement (NOT implemented here, requires expanded scope):
/// TorrServer exposes <c>GET /shutdown</c> on the HTTP API
/// (<c>server/web/api/shutdown.go</c> in <c>MatriX.150</c>) that returns
/// 200 immediately and calls <c>torr.Shutdown()</c> after a 1s sleep.
/// It honours Basic-auth (if the user enabled <c>--httpauth</c>) and
/// returns 403 if <c>--rdb</c> (read-only DB) is set without a reason
/// segment. Adopting it needs:
///   - <c>ShutdownAsync()</c> added to <c>ITorrServerClient</c> /
///     <c>TorrServerHttpClient</c> with Basic-auth header injection.
///   - Credentials resolution (we currently have no auth path on the
///     Windows client side).
///   - A decision on whether <c>--rdb</c> installations should be
///     rejected at start time or treated as a stop fallback.
///   - Wiring the call into <see cref="StopAsync"/> before the 3s wait,
///     so the server-side 1s delay fits the existing budget.
/// Tracked as a candidate for W04.4 / W08, not in scope for this fix.
///
/// This mirrors the INTENT of the Swift <c>SIGTERM → 3s → SIGKILL</c>
/// sequence (give it a moment, then force-terminate) without claiming
/// parity with its SIGTERM mechanism. Live runtime validation of start,
/// stop, readiness and rollback still requires a Windows 11 smoke test
/// before W04 can move out of <c>review</c>.
/// </summary>
public sealed class TorrServerProcessManager : ITorrServerProcessController, IDisposable
{
    private static readonly TimeSpan DefaultGracefulWait = TimeSpan.FromSeconds(3);

    private readonly object _sync = new();
    private readonly IBackendLogger _logger;
    private Process? _process;
    private bool _disposed;
    private TorrServerProcessState _state = new(TorrServerProcessStatus.Stopped);

    public TorrServerProcessManager(IBackendLogger? logger = null)
    {
        _logger = logger ?? NullBackendLogger.Instance;
    }

    public event EventHandler<TorrServerProcessState>? StateChanged;

    public TorrServerProcessState State
    {
        get { lock (_sync) return _state; }
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                if (_process is null) return false;
                // ProbeExit returns Unknown on InvalidOperationException
                // (wrapper disposed) and on Win32Exception (kernel query
                // failed). In both cases we cannot claim "running" —
                // the consumer should consult State.Status instead.
                return ProbeExit(_process) == ProcessProbeOutcome.Alive;
            }
        }
    }

    public int? ProcessId
    {
        get
        {
            lock (_sync)
            {
                if (_process is null) return null;
                if (ProbeExit(_process) != ProcessProbeOutcome.Alive) return null;
                try { return _process.Id; }
                catch (InvalidOperationException) { return null; }
                catch (System.ComponentModel.Win32Exception) { return null; }
            }
        }
    }

    public string DataDirectory => TorrServe.Windows.Storage.StoragePaths.TorrServerRoot;

    public void Start(string executablePath)
    {
        var path = Environment.ExpandEnvironmentVariables(executablePath.Trim());
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _logger.Warning("TorrServerProcessManager", "start rejected reason=executable_missing");
            throw new FileNotFoundException("TorrServer executable was not found.", path);
        }
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Warning("TorrServerProcessManager", "start rejected reason=not_exe");
            throw new InvalidOperationException("The selected TorrServer file must be a Windows executable (.exe).");
        }

        lock (_sync)
        {
            // Dispose has begun or completed — refuse to spawn a new
            // TorrServer that could collide with the in-progress
            // dispose of an orphaned wrapper.
            if (_disposed) return;
            if (_process is { HasExited: false }) return;
            Directory.CreateDirectory(DataDirectory);
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.GetFullPath(path),
                    WorkingDirectory = DataDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                },
                EnableRaisingEvents = true
            };
            process.Exited += OnProcessExited;
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Windows did not start the TorrServer process.");
                _process?.Dispose();
                _process = process;
                SetState(new TorrServerProcessState(TorrServerProcessStatus.Running, process.Id));
                _logger.Information("TorrServerProcessManager", $"started pid={process.Id} file={Path.GetFileName(path)}");
            }
            catch (Exception error)
            {
                process.Dispose();
                SetState(new TorrServerProcessState(TorrServerProcessStatus.Failed, Error: error.Message));
                _logger.Error("TorrServerProcessManager", $"start failed file={Path.GetFileName(path)} error={error.GetType().Name}", error);
                throw;
            }
        }
    }

    /// <summary>
    /// Stops the TorrServer child if one is running. Idempotent.
    ///
    /// Order of operations:
    ///   1. Capture the current <see cref="Process"/> under the lock and
    ///      transition to <see cref="TorrServerProcessStatus.Stopping"/>.
    ///   2. Wait up to <paramref name="gracefulWait"/> (default 3s) for
    ///      the child to self-exit. This is a passive grace window — no
    ///      signal is sent. <paramref name="cancellationToken"/> cancels
    ///      the wait; the method then proceeds to <c>Kill</c> regardless,
    ///      matching the Swift <c>forceStopWorkItem</c> behaviour.
    ///   3. If still alive after the wait, call
    ///      <see cref="Process.Kill(bool)"/> with <c>entireProcessTree:
    ///      true</c>, retry with <c>entireProcessTree: false</c> on a
    ///      <see cref="System.ComponentModel.Win32Exception"/>, then wait
    ///      up to another <paramref name="gracefulWait"/> for the kernel
    ///      to release the handle. The bound is enforced by a fresh
    ///      <see cref="CancellationTokenSource"/> so a stuck child can
    ///      never pin the caller.
    ///   4. If exit was confirmed (HasExited == true via the wrapper,
    ///      or OnProcessExited already cleaned up), publish the terminal
    ///      state and release ownership by disposing the wrapper and
    ///      nulling <c>_process</c>. If exit was NOT confirmed — Kill
    ///      failed AND the bounded wait expired — publish
    ///      <see cref="TorrServerProcessStatus.Failed"/> with the
    ///      diagnostic in <see cref="TorrServerProcessState.Error"/>
    ///      and KEEP <c>_process</c> non-null. The retained wrapper is
    ///      the only handle we hold on the orphan; a subsequent
    ///      <see cref="Start"/> will see <c>_process.HasExited == false</c>
    ///      and refuse to launch a duplicate.
    ///
    /// This method does NOT throw on user cancellation: Swift's
    /// <c>stop(completion:)</c> queues completions and resolves silently,
    /// and we follow the same shape. <paramref name="cancellationToken"/>
    /// only shortens the grace wait; the kill + bounded wait still
    /// complete so no child process is silently abandoned — at worst we
    /// publish <see cref="TorrServerProcessStatus.Failed"/> while still
    /// holding the wrapper.
    /// </summary>
    public async Task StopAsync(TimeSpan? gracefulWait = null, CancellationToken cancellationToken = default)
    {
        Process? process;
        int processId;
        lock (_sync)
        {
            // After Dispose, _process is null and _disposed is true. StopAsync
            // must be a no-op here: there is nothing to stop, the terminal
            // state was already published by Dispose, and we must not race
            // with a second StopAsync that retries the kill. The user
            // contract is "StopAsync after Dispose returns immediately
            // without touching _process or republishing state".
            if (_disposed) return;
            process = _process;
            if (process is null)
            {
                // Preserve any terminal state already published (e.g. by
                // Dispose or by OnProcessExited). Only publish Stopped if
                // the current state is non-terminal (Running or Stopping) —
                // a concurrent Dispose may have just published Failed with
                // the captured PID, and we must not erase it.
                if (_state.Status == TorrServerProcessStatus.Running ||
                    _state.Status == TorrServerProcessStatus.Stopping)
                {
                    SetState(new TorrServerProcessState(TorrServerProcessStatus.Stopped));
                }
                return;
            }
            // Probe the wrapper state per .NET 8 semantics. Only a clean
            // HasExited == true counts as confirmed exit. InvalidOperation
            // and Win32Exception both mean "I cannot determine the state"
            // (see ProcessProbeOutcome); OnProcessExited is the only path
            // that disposes the wrapper and publishes the terminal state,
            // so the ReferenceEquals gate below is the real confirmation.
            switch (ProbeExit(process))
            {
                case ProcessProbeOutcome.Exited:
                    // Read ExitCode BEFORE disposing the wrapper so we can
                    // mirror OnProcessExited's exit-code-aware terminal
                    // state. After Dispose, ExitCode throws
                    // InvalidOperationException (per .NET 8 source: Close
                    // clears _haveProcessHandle, EnsureState(State.Exited)
                    // then throws NoProcessHandle / NoAssociatedProcess).
                    int? earlyExitCode = null;
                    try { earlyExitCode = process.ExitCode; }
                    catch (InvalidOperationException) { /* wrapper state degraded */ }
                    catch (System.ComponentModel.Win32Exception) { /* kernel query failed */ }

                    // Release ownership if we still hold this exact wrapper.
                    // ReferenceEquals prevents double-dispose across concurrent
                    // StopAsync callers and across StopAsync vs OnProcessExited.
                    if (ReferenceEquals(_process, process))
                    {
                        _process.Dispose();
                        _process = null;
                    }

                    // Do not overwrite a Failed already published by
                    // OnProcessExited or by a previous StopAsync caller.
                    // Mirrors Swift's handleTermination (Sources/Features/
                    // Server/Services/TorrServerProcessController.swift:117)
                    // "do not erase .failed" invariant. The PID is omitted
                    // from the state record to match OnProcessExited exactly;
                    // the exit code is embedded in Error.
                    if (_state.Status == TorrServerProcessStatus.Failed)
                    {
                        return;
                    }

                    TorrServerProcessState earlyExitState =
                        earlyExitCode is { } code && code != 0
                            ? new TorrServerProcessState(
                                TorrServerProcessStatus.Failed,
                                Error: $"TorrServer exited with code {code}.")
                            : earlyExitCode is null
                                // User constraint: do not claim success when
                                // ExitCode cannot be read — surface Failed so
                                // the consumer can react instead of seeing a
                                // misleading Stopped.
                                ? new TorrServerProcessState(
                                    TorrServerProcessStatus.Failed,
                                    Error: "TorrServer exited; exit code unavailable.")
                                : new TorrServerProcessState(TorrServerProcessStatus.Stopped);
                    SetState(earlyExitState);
                    return;
                case ProcessProbeOutcome.Unknown:
                    // Wrapper is in a degraded state. Do NOT early-return
                    // with Stopped (we have no evidence of exit). Check
                    // whether OnProcessExited already cleaned up; if not,
                    // fall through to grace + Kill — the Kill on a
                    // disposed/dead wrapper will throw InvalidOperation
                    // Exception which we catch at line ~259.
                    if (!ReferenceEquals(_process, process))
                    {
                        // OnProcessExited (or a concurrent Dispose) already
                        // cleaned up. Do not overwrite a terminal Failed
                        // already published by Dispose; only publish Stopped
                        // if the current state is non-terminal.
                        if (_state.Status == TorrServerProcessStatus.Running ||
                            _state.Status == TorrServerProcessStatus.Stopping)
                        {
                            SetState(new TorrServerProcessState(TorrServerProcessStatus.Stopped));
                        }
                        return;
                    }
                    break;
                case ProcessProbeOutcome.Alive:
                    break;
            }
            try { processId = process.Id; }
            catch (InvalidOperationException)
            {
                processId = 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                processId = 0;
            }
            SetState(new TorrServerProcessState(TorrServerProcessStatus.Stopping, processId));
            _logger.Information("TorrServerProcessManager", $"stop requested pid={processId}");
        }

        var grace = gracefulWait ?? DefaultGracefulWait;
        string? forceKillError = null;
        bool confirmedExit = false;

        // Passive grace: wait up to `grace` for the child to self-exit.
        // The wait is wrapped in its own CTS so cancellationToken is
        // honoured without throwing out of StopAsync. We do NOT call
        // CloseMainWindow — it is a no-op for a console-mode Go child
        // and posting WM_CLOSE to IntPtr.Zero returns false silently.
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(grace);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Grace expired or caller cancelled. Fall through to Kill.
            }
        }

        // After the grace window, probe the wrapper state. Unknown here
        // means we cannot tell whether the child is alive — be conservative
        // and try Kill anyway. Exited means we can skip Kill and treat the
        // wrapper as confirmed-dead on the next re-probe.
        bool stillAlive;
        switch (ProbeExit(process))
        {
            case ProcessProbeOutcome.Alive:
                stillAlive = true;
                break;
            case ProcessProbeOutcome.Exited:
                stillAlive = false;
                break;
            default: // Unknown
                stillAlive = true;
                break;
        }

        if (stillAlive)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process exited between HasExited and Kill — accept it.
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                // Access denied or the process tree is partially owned.
                // Retry once targeting the root only (a descendant we
                // cannot signal may not block the parent from exiting).
                try { process.Kill(entireProcessTree: false); }
                catch (System.ComponentModel.Win32Exception retry)
                {
                    forceKillError = $"tree: {error.Message}; root: Win32 {retry.NativeErrorCode}: {retry.Message}";
                }
                catch (InvalidOperationException retry)
                {
                    forceKillError = $"tree: {error.Message}; root: wrapper degraded ({retry.Message})";
                }
                if (forceKillError is null) forceKillError = error.Message;
            }
            catch (AggregateException aggEx)
            {
                // .NET 8 Kill(entireProcessTree: true) wraps per-node failures
                // (root and descendants) into AggregateException. Per
                // Process.NonUap.cs the aggregate is thrown iff KillTree()
                // returned a non-empty list, i.e. at least one node could not
                // be terminated but some may have succeeded. Root killed first
                // inside KillTree (Process.Win32.cs), so the root is either
                // already dying (silent root-kill success) or its failure is
                // already in InnerExceptions[0]; we do NOT retry root-only —
                // PID-recycling risk if the root already died, and a protected
                // root would fail with the same Win32Exception a second time.
                // Flatten and surface every inner so the operator can recover;
                // no leading "Kill:" here — the existing post-Kill-wait message
                // composition adds that prefix as needed.
                var inners = aggEx.Flatten().InnerExceptions;
                if (inners.Count == 0)
                {
                    forceKillError = "tree-kill: AggregateException with no inner exceptions";
                }
                else
                {
                    var parts = new string[inners.Count];
                    for (int i = 0; i < inners.Count; i++)
                    {
                        var inner = inners[i];
                        parts[i] = inner is System.ComponentModel.Win32Exception w
                            ? $"Win32 {w.NativeErrorCode}: {w.Message}"
                            : $"{inner.GetType().Name}: {inner.Message}";
                    }
                    forceKillError = $"tree-kill: {string.Join("; ", parts)}";
                }
            }

            // Bound the post-Kill wait with a fresh CTS so we never hang
            // indefinitely on a child that Kill could not terminate.
            // The grace value is reused as the upper bound — generous
            // enough for a normal teardown, short enough that a stuck
            // process does not pin the caller.
            using (var finalTimeout = new CancellationTokenSource(grace))
            {
                try
                {
                    await process.WaitForExitAsync(finalTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    forceKillError ??= "TerminateProcess timed out";
                }
                catch (ObjectDisposedException) { /* OnProcessExited disposed us mid-wait */ }
                catch (InvalidOperationException) { /* ditto */ }
                catch (System.ComponentModel.Win32Exception error)
                {
                    forceKillError ??= error.Message;
                }
            }

            // Re-probe: a clean HasExited == true is the only wrapper-level
            // signal that proves the OS child has exited. Unknown means we
            // cannot tell (InvalidOperationException = wrapper disposed by
            // another path; Win32Exception = kernel query failed) — neither
            // proves exit, so we must retain the wrapper to avoid orphaning
            // a still-alive child. The ObjectDisposedException→OnProcessExited
            // path is already handled by the WaitForExitAsync catch above:
            // when OnProcessExited fires it disposes the wrapper, which makes
            // the subsequent ProbeExit return Unknown, but our State has
            // already been published by OnProcessExited and the final lock's
            // ReferenceEquals gate prevents us from clobbering it.
            switch (ProbeExit(process))
            {
                case ProcessProbeOutcome.Exited:
                    confirmedExit = true;
                    break;
                case ProcessProbeOutcome.Alive:
                    confirmedExit = false;
                    break;
                default: // Unknown
                    confirmedExit = false;
                    break;
            }
        }
        else
        {
            confirmedExit = true;
        }

        TorrServerProcessState finalState;
        bool retainWrapper = false;

        if (!confirmedExit)
        {
            // Kill failed AND bounded wait expired: the OS child is
            // genuinely alive. Preserve ownership — do NOT dispose the
            // wrapper and do NOT null _process. The retained wrapper is
            // the only handle we hold on the orphan; a subsequent Start
            // (line 93) must observe _process.HasExited == false and
            // refuse to launch a duplicate TorrServer. A second
            // StopAsync will reuse the same wrapper for another kill
            // attempt. If the orphan eventually self-exits,
            // OnProcessExited will fire and clean up — that path is
            // the only legal way _process becomes null again, and it
            // will publish Stopped or Failed based on the exit code.
            retainWrapper = true;
            finalState = new TorrServerProcessState(
                TorrServerProcessStatus.Failed,
                processId,
                $"TorrServer could not be terminated: {forceKillError ?? "Kill did not return and HasExited is false"}");
        }
        else if (forceKillError is not null)
        {
            // Kill reported an error but the OS child eventually exited
            // anyway (or the wrapper was disposed by OnProcessExited
            // mid-wait). Surface the diagnostic, but the exit itself
            // happened — we can release ownership.
            finalState = new TorrServerProcessState(
                TorrServerProcessStatus.Failed,
                processId,
                $"TorrServer exited after Kill error: {forceKillError}");
        }
        else
        {
            // We initiated the kill; OnProcessExited handles the canonical
            // terminal state under the Stopping branch. If we win the race
            // here, publish Stopped with the captured PID — non-zero exit
            // codes (including -1 from TerminateProcess) are not failures.
            // F-10: the previous non-zero/zero exit-code branches produced
            // the same state and are collapsed into this one.
            finalState = new TorrServerProcessState(TorrServerProcessStatus.Stopped, processId);
        }

        lock (_sync)
        {
            if (!ReferenceEquals(_process, process))
            {
                // OnProcessExited (or a prior concurrent StopAsync that
                // ran the same code path) has already replaced or nulled
                // _process. Do not double-dispose; the published state
                // already reflects the exit. We do NOT publish our
                // finalState here because OnProcessExited owns the
                // terminal transition (Stopped or Failed with exit code)
                // for this wrapper.
                return;
            }

            if (retainWrapper)
            {
                // KEEP _process. _process.HasExited == false will block
                // any subsequent Start. Publish Failed so the consumer
                // sees a coherent picture (State == Failed while
                // IsRunning == true).
                SetState(finalState);
                _logger.Error("TorrServerProcessManager", $"stop failed pid={processId} error={finalState.Error}");
                return;
            }

            // Clean exit path: dispose + null, then publish.
            _process.Dispose();
            _process = null;

            // Do not overwrite a terminal state already published by
            // OnProcessExited (Stopped under Stopping) or by our own
            // retainWrapper arm (Failed when exit was not confirmed).
            if (_state.Status == TorrServerProcessStatus.Stopped ||
                _state.Status == TorrServerProcessStatus.Failed)
            {
                if (forceKillError is not null)
                    _logger.Warning("TorrServerProcessManager", $"stop completed after kill error pid={processId}");
                return;
            }
            SetState(finalState);
            if (finalState.Status == TorrServerProcessStatus.Failed)
                _logger.Warning("TorrServerProcessManager", $"stop completed with error pid={processId} error={finalState.Error}");
            else
                _logger.Information("TorrServerProcessManager", $"stopped pid={processId}");
        }
    }

    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        if (sender is not Process process) return;
        lock (_sync)
        {
            if (!ReferenceEquals(_process, process)) return;

            // Do not erase a Failed already published by StopAsync's
            // retainWrapper path or by Dispose's !confirmed path. The
            // ThreadPool Exited callback may fire long after StopAsync
            // gave up — only OnProcessExited (or a successful exit)
            // may transition the state.
            if (_state.Status == TorrServerProcessStatus.Failed) return;

            // Capture PID + exit code BEFORE disposing the wrapper;
            // both throw InvalidOperationException after Dispose.
            int? pid = null;
            try { pid = process.Id; }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            int exitCode = 0;
            bool exitCodeKnown = false;
            try { exitCode = process.ExitCode; exitCodeKnown = true; }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            _process.Dispose();
            _process = null;

            // Swift parity (TorrServerProcessController.swift:117):
            //   wasStopping || terminationStatus == 0 -> .stopped
            //   else -> .failed("exited with code N")
            // During Stopping we initiated the kill — non-zero exit
            // code (e.g. -1 from TerminateProcess) is the documented
            // result of Kill(), not a failure.
            TorrServerProcessState final = _state.Status == TorrServerProcessStatus.Stopping
                ? new TorrServerProcessState(TorrServerProcessStatus.Stopped, pid)
                : (exitCodeKnown && exitCode != 0)
                    ? new TorrServerProcessState(TorrServerProcessStatus.Failed, pid,
                        $"TorrServer exited with code {exitCode}.")
                    : new TorrServerProcessState(TorrServerProcessStatus.Stopped, pid);
            SetState(final);
            if (final.Status == TorrServerProcessStatus.Failed)
                _logger.Error("TorrServerProcessManager", $"process exited pid={pid} exitCode={(exitCodeKnown ? exitCode.ToString() : "unknown")} error={final.Error}");
            else
                _logger.Information("TorrServerProcessManager", $"process exited pid={pid} exitCode={(exitCodeKnown ? exitCode.ToString() : "unknown")}");
        }
    }

    private void SetState(TorrServerProcessState state)
    {
        _state = state;
        StateChanged?.Invoke(this, state);
    }

    /// <summary>
    /// Best-effort synchronous disposal.
    ///
    /// Contract: this method does NOT guarantee the TorrServer child is
    /// terminated. Callers SHOULD prefer
    /// <c>StopAsync(CancellationToken.None).GetAwaiter().GetResult()</c>
    /// before disposing so the bounded async wait + ownership-retention
    /// invariants of <see cref="StopAsync"/> apply (calling StopAsync
    /// directly from a WinUI UI thread inside Dispose is also risky due
    /// to sync-over-async reentrancy, so this synchronous fallback exists
    /// for DI shutdown / finalizer paths that cannot await).
    ///
    /// All cleanup runs under the shared <c>_sync</c> lock so that:
    ///   - <see cref="Start"/> cannot spawn a second TorrServer while
    ///     Dispose is finalizing (<c>_disposed</c> flag);
    ///   - <c>_process</c> is NOT nulled and the <see cref="Process"/>
    ///     wrapper is NOT released until the bounded wait completes;
    ///   - <see cref="OnProcessExited"/> and <see cref="StopAsync"/>
    ///     serialize against the cleanup and cannot clobber the
    ///     terminal state we publish here.
    ///
    /// Sequence under the lock (1 s upper bound, held throughout):
    ///   1. Mark <c>_disposed = true</c> (idempotent + blocks new Start).
    ///   2. Capture PID (safe while wrapper is alive).
    ///   3. ProbeExit → Kill if needed.
    ///   4. <c>WaitForExit(1000)</c> — bounded, return value drives
    ///      <c>confirmed</c>.
    ///   5. Read <c>ExitCode</c> if confirmed.
    ///   6. Dispose wrapper, null <c>_process</c>, publish terminal state.
    /// </summary>
    public void Dispose()
    {
        Process? captured;
        int? capturedPid;
        bool confirmed;
        int? exitCode;
        string? waitError = null;

        // Outer safety net: narrow. We let any non-catastrophic exception
        // (a buggy StateChanged subscriber, NRE in a helper, etc.) propagate
        // to the caller — hiding bugs in Dispose is worse than leaking them.
        // Only truly catastrophic CLR conditions (OOM, AV, stack overflow)
        // are swallowed; _disposed was set early under the lock, so future
        // Dispose / Start / StopAsync calls early-return cleanly.
        try
        {
            lock (_sync)
            {
                if (_disposed) return;          // idempotent
                _disposed = true;                // block new Start from now on

                captured = _process;
                capturedPid = null;
                try
                {
                    if (captured is not null) capturedPid = captured.Id;
                }
                catch (InvalidOperationException) { capturedPid = null; }
                catch (System.ComponentModel.Win32Exception) { capturedPid = null; }

                if (captured is not null)
                {
                    bool wasExited = ProbeExit(captured) == ProcessProbeOutcome.Exited;

                    string? killError = null;
                    if (!wasExited)
                    {
                        try { captured.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException ex) { killError = ex.Message; }
                        catch (System.ComponentModel.Win32Exception ex)
                        {
                            killError = $"Win32 {ex.NativeErrorCode}: {ex.Message}";
                        }
                        catch (AggregateException aggEx)
                        {
                            // .NET 8 Kill(entireProcessTree: true) wraps per-node failures
                            // (root and descendants) into AggregateException. Per
                            // Process.NonUap.cs the aggregate is thrown iff KillTree()
                            // returned a non-empty list, i.e. at least one node could not
                            // be terminated but some may have succeeded. Process.Win32.cs
                            // KillTree is pre-order DFS: root's Kill() runs first, then
                            // foreach direct child with recursive KillTree(child.Handle)
                            // before the next sibling. InnerExceptions therefore follow
                            // pre-order DFS — root failure (if any) at index 0, then
                            // child1's subtree failures, then child2's subtree failures.
                            // The IsSelfOrDescendantOf guard in NonUap.cs raises
                            // InvalidOperationException at top level (never inside the
                            // aggregate), and KillTree only catches Win32Exception per
                            // node. No "Kill:" prefix here — the fold further below
                            // (waitError = "Kill: {killError}") owns the single prefix.
                            var inners = aggEx.Flatten().InnerExceptions;
                            if (inners.Count == 0)
                            {
                                killError = "AggregateException with no inner exceptions";
                            }
                            else
                            {
                                var parts = new string[inners.Count];
                                for (int i = 0; i < inners.Count; i++)
                                {
                                    var inner = inners[i];
                                    parts[i] = inner is System.ComponentModel.Win32Exception w
                                        ? $"Win32 {w.NativeErrorCode}: {w.Message}"
                                        : $"{inner.GetType().Name}: {inner.Message}";
                                }
                                killError = string.Join("; ", parts);
                            }
                        }
                    }

                    // Wait BEFORE disposing the wrapper. WaitForExit(int)
                    // is documented to throw Win32Exception or SystemException
                    // on .NET 8; the runtime realises the "no associated
                    // process" case as InvalidOperationException (NoAssociatedProcess /
                    // ProcessIdRequired), which means the wrapper was
                    // disposed/closed — NOT proof that the child exited.
                    //
                    // We hold _sync for the entire Dispose window, so a
                    // concurrent OnProcessExited cannot tear the wrapper
                    // down mid-wait. An IOE here therefore means the wrapper
                    // has degraded (kernel handle closed externally, GC
                    // finalizer raced, etc.) — we have no exit confirmation.
                    // Per the user constraint, both IOE and Win32Exception
                    // map to confirmed=false and surface a diagnostic in
                    // State.Error; Stopped is published only on confirmed
                    // exit with a readable exit code.
                    confirmed = false;
                    if (wasExited)
                    {
                        confirmed = true;
                    }
                    else
                    {
                        try
                        {
                            confirmed = captured.WaitForExit(1000);
                        }
                        catch (InvalidOperationException ex)
                        {
                            // Wrapper degraded. One last probe via Refresh +
                            // HasExited may recover a clean exit signal
                            // (some kernels clear state but keep the handle
                            // valid for one more query).
                            try { captured.Refresh(); }
                            catch (InvalidOperationException) { }
                            catch (System.ComponentModel.Win32Exception) { }
                            try
                            {
                                if (captured.HasExited) confirmed = true;
                            }
                            catch (InvalidOperationException) { }
                            catch (System.ComponentModel.Win32Exception) { }
                            if (!confirmed)
                            {
                                waitError = $"WaitForExit InvalidOperationException: {ex.Message}";
                            }
                        }
                        catch (System.ComponentModel.Win32Exception ex)
                        {
                            waitError = $"WaitForExit Win32 {ex.NativeErrorCode}: {ex.Message}";
                        }
                    }

                    exitCode = null;
                    if (confirmed)
                    {
                        try
                        {
                            if (captured.HasExited) exitCode = captured.ExitCode;
                        }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }

                    // Fold Kill's diagnostic into the !confirmed Failed state
                    // when the wait itself did not produce a more specific
                    // error. Kill-failed but wait-returned-false is the most
                    // common cause of an unconfirmed exit and the operator
                    // needs the Win32 code to decide between ACCESS_DENIED
                    // (caller rights) and protected-process refusal.
                    if (!confirmed && waitError is null && killError is not null)
                    {
                        waitError = $"Kill: {killError}";
                    }

                    // ReferenceEquals gate: a concurrent OnProcessExited may
                    // have replaced _process with a different wrapper (unlikely
                    // but possible if a new Start raced ahead — though
                    // _disposed should have blocked it). Defensive.
                    //
                    // NOTE: on the !confirmed path the OS child may still be
                    // alive (Kill failed or wait errored). We null _process
                    // anyway because we hold the only strong reference via
                    // `captured`, and the OS child becomes an orphan. The
                    // captured PID is surfaced in State.Error so the operator
                    // can recover with `taskkill /pid {capturedPid} /T /F`.
                    // After Dispose, Start is blocked by _disposed and
                    // StopAsync early-returns on _disposed — there is no
                    // re-stop path through this manager.
                    if (ReferenceEquals(_process, captured))
                    {
                        try { captured.Dispose(); } catch { }
                        _process = null;
                    }
                }
                else
                {
                    confirmed = true;
                    exitCode = null;
                }

                // Build the terminal state. Per user constraint: do NOT
                // claim Stopped if exit was not confirmed or if ExitCode is
                // unreadable. Publish under the lock so concurrent StopAsync
                // and OnProcessExited cannot clobber.
                // On confirmed exit (any code) -> Stopped with captured PID. We
                // initiated the kill; the exit IS the terminal event. Failed is
                // reserved for !confirmed (Kill failed + wait timed out + process
                // may still be alive — operator must use taskkill on the captured PID).
                TorrServerProcessState finalState = captured is null
                    ? new TorrServerProcessState(TorrServerProcessStatus.Stopped)
                    : !confirmed
                        ? new TorrServerProcessState(
                            TorrServerProcessStatus.Failed,
                            capturedPid,
                            waitError is null
                                ? "Dispose completed before the TorrServer child could be confirmed terminated; PID may still be alive."
                                : $"Dispose completed before the TorrServer child could be confirmed terminated; PID may still be alive. {waitError}")
                        : new TorrServerProcessState(TorrServerProcessStatus.Stopped, capturedPid);

                // Don't overwrite a terminal state already published by
                // OnProcessExited or StopAsync.
                if (_state.Status == TorrServerProcessStatus.Stopped ||
                    _state.Status == TorrServerProcessStatus.Failed)
                {
                    return;
                }
                SetState(finalState);
                if (finalState.Status == TorrServerProcessStatus.Failed)
                    _logger.Warning("TorrServerProcessManager", $"dispose left unconfirmed process pid={capturedPid}");
            }
        }
        catch (Exception ex) when (ex is OutOfMemoryException
                                     || ex is StackOverflowException
                                     || ex is AccessViolationException)
        {
            // Truly catastrophic CLR condition. _disposed is true; the
            // manager is in a terminal state from the caller's perspective.
            // The OS child may still be alive — operator must use the
            // captured PID (if the per-step code reached SetState before
            // the throw) or external `taskkill /pid {capturedPid} /T /F`.
        }
        // shortcut: 1s UI bound on Dispose. If a UI thread needs to call
        // Dispose, route through StopAsync(...).GetAwaiter().GetResult()
        // first to avoid blocking the dispatcher.
    }

    /// <summary>
    /// Outcome of probing <see cref="Process.HasExited"/>.
    /// </summary>
    private enum ProcessProbeOutcome
    {
        /// <summary>
        /// The wrapper reported <c>HasExited == true</c> without throwing.
        /// This is the ONLY outcome that proves the OS child has terminated.
        /// </summary>
        Exited,

        /// <summary>
        /// The wrapper reported <c>HasExited == false</c> without throwing.
        /// The OS child is still running as far as the kernel handle can
        /// tell.
        /// </summary>
        Alive,

        /// <summary>
        /// The wrapper-level state could not be determined. Per .NET 8
        /// semantics this covers <see cref="InvalidOperationException"/>
        /// ("No process is associated with this object" — wrapper disposed
        /// or never associated), <see cref="System.ComponentModel.Win32Exception"/>
        /// ("The exit code for the process could not be retrieved" — kernel
        /// query failed), and <see cref="ObjectDisposedException"/>
        /// (defensive — not documented for <c>HasExited</c> but possible if
        /// Dispose runs concurrently). None of these prove the process
        /// exited; callers MUST treat Unknown as "cannot claim exit" and
        /// prefer the conservative (Alive / retain-wrapper) path.
        /// </summary>
        Unknown,
    }

    /// <summary>
    /// Probes <see cref="Process.HasExited"/> using the documented .NET 8
    /// exception contract. Only a clean boolean return maps to
    /// <see cref="ProcessProbeOutcome.Exited"/> or
    /// <see cref="ProcessProbeOutcome.Alive"/>; every documented exception
    /// maps to <see cref="ProcessProbeOutcome.Unknown"/>.
    /// </summary>
    private static ProcessProbeOutcome ProbeExit(Process process)
    {
        try
        {
            return process.HasExited
                ? ProcessProbeOutcome.Exited
                : ProcessProbeOutcome.Alive;
        }
        catch (InvalidOperationException)
        {
            // .NET 8 source: EnsureState(State.Associated) throws
            // SR.NoAssociatedProcess when _haveProcessId/_haveProcessHandle
            // are both false (typically after Dispose/Close). ObjectDisposed
            // Exception derives from InvalidOperationException on .NET 8 and
            // is therefore covered by this catch. NOT proof of exit; the
            // OnProcessExited callback is the only path that disposes the
            // wrapper here, so ReferenceEquals in the final lock will gate
            // the actual cleanup.
            return ProcessProbeOutcome.Unknown;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // .NET 8 source: UpdateHasExited -> GetProcessHandle/OpenProcess
            // fails (ERROR_ACCESS_DENIED, ERROR_INVALID_PARAMETER, etc.) or
            // GetExitCodeProcess fails. NOT proof of exit.
            return ProcessProbeOutcome.Unknown;
        }
    }
}
