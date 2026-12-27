using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// User-facing handle for the offline-download slice. Holds no per-call
/// state; delegates everything to <see cref="IOfflineDownloadStore"/> and
/// the singleton <see cref="OfflineDownloadCoordinator"/>. The actual
/// download loop lives in the coordinator (state machine, queue, active
/// download); this class is the API surface exposed to the Library page
/// and Offline page (via DI).
///
/// All mutating operations are fire-and-forget from the caller's
/// perspective: the coordinator's snapshot propagation is what
/// ultimately surfaces success / failure to the UI.
/// </summary>
public sealed class OfflineDownloader : IOfflineDownloader
{
    private readonly IOfflineDownloadStore _store;
    private readonly OfflineDownloadCoordinator _coordinator;

    // S-F.1 rf12.2: forward coordinator Rows INCC so LibraryViewModel can
    // re-prime _offlineStatusByFile after InitializeAsync lands history
    // rows asynchronously. Without this, the first RebuildCards runs
    // against an empty cache and DownloadedVisible stays false until the
    // user navigates Library → Offline → Library.
    public event EventHandler? RowsChanged;

    public OfflineDownloader(IOfflineDownloadStore store, OfflineDownloadCoordinator coordinator)
    {
        _store = store;
        _coordinator = coordinator;
        _coordinator.Rows.CollectionChanged += (_, _) => RowsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public async Task<OfflineDownloadSnapshot> EnqueueAsync(OfflineDownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = await _coordinator.EnqueueAsync(request, cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    /// <inheritdoc />
    public Task CancelAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.CancelAsync(destinationPath, cancellationToken);

    /// <inheritdoc />
    public Task RetryAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.RetryAsync(destinationPath, cancellationToken);

    /// <inheritdoc />
    public Task RemoveAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.RemoveAsync(destinationPath, cancellationToken, confirmed: true);

    /// <inheritdoc />
    public Task PauseAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.PauseAsync(destinationPath, cancellationToken);

    /// <inheritdoc />
    public Task ResumeAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.ResumeAsync(destinationPath, cancellationToken);

    /// <inheritdoc />
    public IReadOnlyList<OfflineDownloadSnapshot> GetCurrentSnapshots()
    {
        // Snapshot the live ObservableCollection under the row collection's
        // own dispatch boundary. The coordinator's rows are mutated on the
        // UI thread; we read them on the UI thread (LibraryVM is bound to
        // the same dispatcher). No lock needed — the collection itself is
        // mutated only via RunOnDispatcherAsync, and the caller is on the
        // UI thread when this method is invoked from OnNavigatedTo /
        // EnqueueOfflineDownloadAsync.
        var list = new List<OfflineDownloadSnapshot>(_coordinator.Rows.Count);
        foreach (var row in _coordinator.Rows)
        {
            list.Add(row.Snapshot);
        }
        return list;
    }
}
