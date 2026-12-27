namespace TorrServe.Windows.ViewModels;

// S-D-2: per-process snapshot for the "Stop external TorrServer copies"
// confirmation flow. Captured at scan time so the Stop button can
// verify the same instance before issuing Kill (PID reuse on Windows
// means a fresh Process.GetProcessById could match an unrelated
// process). `StartedAtUtc` is the strongest cross-scan identity we
// have on Windows without WMI; combined with PID and the implicit
// "TorrServer" ProcessName filter it makes the kill decision
// safe-by-construction. `ExecutablePath` may be empty when the kernel
// query is denied (Win32Exception on MainModule) — the confirmation
// UI shows "(path unavailable)" rather than failing the stop.
//
// Top-level in the ViewModels namespace (not nested inside
// SettingsViewModel) so the XAML `x:DataType="vm:ExternalTorrServerProcess"`
// reference resolves without the `+` nested-type delimiter.
public sealed record ExternalTorrServerProcess(
    int Pid,
    System.DateTime StartedAtUtc,
    string ExecutablePath,
    bool IsAccessible);
