using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
// rf3-bis / S-F: Send-to-Recycle-Bin via Microsoft.VisualBasic.FileIO.
// BCL-native (Microsoft.NETCore.App shared framework, no NuGet, no WinForms dep).
using Microsoft.VisualBasic.FileIO;
using Microsoft.UI.Dispatching;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Core.Services.TorrentMetainfo;
using TorrServe.Windows.Settings;
using TorrServe.Windows.Storage;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Services;

/// <summary>
/// Singleton state machine for the offline-download slice. Owns the
/// queue + the single-active-download invariant, persists state via
/// <see cref="IOfflineDownloadStore"/>, and surfaces live snapshots to
/// the UI through <see cref="Rows"/> and the <see cref="SnapshotChanged"/>
/// event.
///
/// Lifecycle:
/// <list type="bullet">
///   <item>Constructed once by DI (process-lifetime). The constructor
///     loads queue + checkpoint + history from disk and classifies
///     each entry into the initial <see cref="Rows"/> collection.
///     A checkpoint is reconciled against the files on disk
///     (<see cref="ReconcileCheckpointAsync"/>): an unfinished partial
///     is restored as <see cref="OfflineDownloadStatus.Paused"/> from
///     its actual size (Silicon parity) and only auto-starts when the
///     exit-pause flag is set, a full-length partial or matching
///     destination is finalized as Completed only when the checkpoint's
///     StreamFinalized marker is true, and a lost or oversized partial
///     otherwise becomes <see cref="OfflineDownloadStatus.Failed"/>.</item>
///   <item><see cref="EnqueueAsync"/> appends to the queue and, if no
///     download is currently active, kicks off the loop.</item>
///   <item>The download loop streams the TorrServer <c>/stream/</c>
///     response into <c>{Destination}.torrserve-part</c>, then atomically
///     renames to <see cref="OfflineDownloadRequest.DestinationPath"/>.
///     On success it appends a history record and clears the checkpoint.
///     On <see cref="OperationCanceledException"/> it deletes the partial
///     and records the cancel. On any other exception it deletes the
///     partial, records the failure message, and clears the checkpoint.</item>
///   <item>All UI-bound updates marshal through the captured
///     <see cref="DispatcherQueue"/>.</item>
/// </list>
/// </summary>
public sealed class OfflineDownloadCoordinator : IDisposable
{
    private readonly IOfflineDownloadStore _store;
    private readonly ITorrServerClient _client;
    private readonly HttpClient _httpClient;
    private readonly DispatcherQueue? _dispatcher;
    private readonly CancellationTokenSource _shutdownCts = new();
    // rf3: settings access for the configured-root pre-check in StartDownload.
    private readonly IAppSettingsStore _appSettingsStore;
    // R-25 A0: captured .torrent metadata source for piece-hash verification.
    // Null in old test/composition paths -> content stays Unverified.
    private readonly TorrentMetadataStore? _metadataStore;
    private readonly IBackendLogger _logger;

    // SP-23 / B-REL-11: mirrors Silicon's autoResumeKey UserDefaults flag.
    // Set only when an active download is paused by app exit; manual Pause
    // clears it, so a relaunch auto-resumes an interrupted download but keeps
    // a user-paused one paused.
    private const string AutoResumeSettingKey = "OfflineDownloadAutoResumePending";

    private readonly object _stateLock = new();
    private readonly List<OfflineDownloadRequest> _queue = new();
    private OfflineDownloadCheckpoint? _active;
    private Task? _activeLoop;
    private CancellationTokenSource? _activeCts;
    // LIB-2-rf1: independent CTS that signals "pause" without deleting the
    // .torrserve-part. The recv-loop checks pauseCt between reads; the new
    // pause-catch clause (before the existing cancel-catch) surfaces .Paused
    // and preserves the checkpoint. Cancel still uses _activeCts as before.
    private CancellationTokenSource? _activePauseCts;
    private bool _disposed;
    // W06.2 review-fix #1: startup recovery race gate. EnqueueAsync awaits
    // this TCS so a user click that lands DURING InitializeAsync's
    // dispatcher-marshalled Rows.Clear + Rows.Add loop cannot have its row
    // wiped by the recovery Rows.Clear().
    private readonly TaskCompletionSource _initializedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ObservableCollection<OfflineDownloadRow> Rows { get; } = new();

    private static OfflineDownloadRow Wrap(OfflineDownloadSnapshot snapshot) => new(snapshot);

    /// <summary>
    /// Raised on the UI thread after any row's snapshot changes. The
    /// OfflineViewModel re-binds <see cref="Rows"/> by raising its own
    /// PropertyChanged; subscribers should re-bind their ItemsSource.
    /// </summary>
    public event EventHandler<OfflineDownloadRow>? SnapshotChanged;

    public OfflineDownloadCoordinator(
        IOfflineDownloadStore store,
        ITorrServerClient client,
        HttpClient httpClient,
        IAppSettingsStore appSettingsStore,
        TorrentMetadataStore? metadataStore = null,
        IBackendLogger? logger = null)
    {
        _store = store;
        _client = client;
        _httpClient = httpClient;
        _appSettingsStore = appSettingsStore;
        _metadataStore = metadataStore;
        _logger = logger ?? NullBackendLogger.Instance;
        try
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();
        }
        catch (Exception)
        {
            // F-01 test host: without the WinAppSDK runtime installed,
            // GetForCurrentThread throws. A null dispatcher is already a
            // supported mode (RunOnDispatcherAsync runs inline).
            _dispatcher = null;
        }
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var queue = await _store.LoadQueueAsync(_shutdownCts.Token).ConfigureAwait(false);
            var checkpoint = await _store.LoadCheckpointAsync(_shutdownCts.Token).ConfigureAwait(false);
            // W10.26: reconcile before loading history so a checkpoint that
            // completed before the last shutdown lands in history for the
            // dedup and completed-path filters below.
            var checkpointRow = checkpoint is null
                ? null
                : await ReconcileCheckpointAsync(checkpoint).ConfigureAwait(false);
            var autoResumePending = await ReadAutoResumeAsync().ConfigureAwait(false);
            var history = await _store.LoadHistoryAsync(_shutdownCts.Token).ConfigureAwait(false);

            // S-F: dedup history by DestinationPath (OrdinalIgnoreCase) — keep
            // the most-recent record per path. Defensive: AppendHistoryAsync
            // already dedups, but a history file written by an older build may
            // still carry duplicates that would otherwise surface as two rows
            // for the same Completed file (and a stale path can leak a
            // file-not-found into the Watch launcher).
            // S-F review-fix #4: use the canonical Windows-path key so
            // separator / trailing-slash / 8.3-short-name variants collapse
            // to a single row.
            var dedupedHistory = history
                .GroupBy(r => JsonOfflineDownloadStore.NormalizePath(r.DestinationPath), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(r => r.CompletedAt).First())
                .ToList();

            var rows = new List<OfflineDownloadSnapshot>();
            if (checkpointRow is not null
                && (checkpointRow.Status != OfflineDownloadStatus.Completed
                    || !dedupedHistory.Any(r => string.Equals(
                        JsonOfflineDownloadStore.NormalizePath(r.DestinationPath),
                        JsonOfflineDownloadStore.NormalizePath(checkpointRow.Request?.DestinationPath),
                        StringComparison.OrdinalIgnoreCase))))
            {
                rows.Add(checkpointRow);
            }
            foreach (var record in dedupedHistory)
            {
                rows.Add(BuildHistoryRow(record));
            }
            foreach (var req in queue)
            {
                rows.Add(new OfflineDownloadSnapshot(OfflineDownloadStatus.Queued, Request: req));
            }

            await RunOnDispatcherAsync(() =>
            {
                // W06.2 review-fix #1: smart merge to avoid wiping rows the
                // user enqueued during recovery. If Rows is empty, clear and
                // add all. If Rows already has entries (user enqueued during
                // recovery), only add rows that are not already present by
                // DestinationPath.
                if (Rows.Count == 0)
                {
                    Rows.Clear();
                    foreach (var r in rows) Rows.Add(Wrap(r));
                }
                else
                {
                    foreach (var r in rows)
                    {
                        if (r.Request is null) { Rows.Add(Wrap(r)); continue; }
                        var key = r.Request.DestinationPath;
                        var existing = Rows.FirstOrDefault(x =>
                            string.Equals(x.Snapshot?.Request?.DestinationPath, key, StringComparison.OrdinalIgnoreCase));
                        if (existing is null) Rows.Add(Wrap(r));
                    }
                }
            }).ConfigureAwait(false);

            // SP-23 / B-REL-11: only a download paused by app exit auto-resumes
            // on launch (autoResumeKey parity with Silicon); a user-paused
            // checkpoint stays Paused until the user clicks Resume.
            OfflineDownloadSnapshot? resumeRow = null;
            if (autoResumePending)
            {
                await SetAutoResumeAsync(false).ConfigureAwait(false);
                if (checkpointRow is { Status: OfflineDownloadStatus.Paused, Request: not null, Checkpoint: not null })
                {
                    resumeRow = checkpointRow;
                }
            }
            if (resumeRow?.Request is not null && resumeRow.Checkpoint is not null)
            {
                StartDownload(resumeRow.Request, resumeRow.Checkpoint);
            }

            // S-F.2: replay persisted Queued rows into _queue so DequeueNextAsync
            // (and any future EnqueueAsync) see them. macOS parity: OfflineDownloadManager
            // restores queuedDownloads in init and starts the head from the app-level
            // server-running signal (AppDelegate+Monitoring.swift:87), unconditional
            // and page-independent; the DI ctor is the Windows equivalent. Dedup:
            // (a) skip if the destination already has a Completed record (prevents
            // silently re-downloading over a finished file via File.Move(overwrite:true)
            // at L659); (b) skip the resume target (resume owns the single active slot);
            // (c) skip if _queue already contains the same path (defensive).
            var completedPaths = new HashSet<string>(
                dedupedHistory.Select(r => JsonOfflineDownloadStore.NormalizePath(r.DestinationPath)),
                StringComparer.OrdinalIgnoreCase);
            var resumePath = resumeRow?.Request is null
                ? null
                : JsonOfflineDownloadStore.NormalizePath(resumeRow.Request.DestinationPath);
            List<OfflineDownloadRequest> toEnqueue;
            lock (_stateLock)
            {
                toEnqueue = queue
                    .Where(req =>
                    {
                        var key = JsonOfflineDownloadStore.NormalizePath(req.DestinationPath);
                        if (completedPaths.Contains(key)) return false;
                        if (resumePath is not null && string.Equals(key, resumePath, StringComparison.OrdinalIgnoreCase)) return false;
                        if (_queue.Any(r => string.Equals(
                                JsonOfflineDownloadStore.NormalizePath(r.DestinationPath), key,
                                StringComparison.OrdinalIgnoreCase))) return false;
                        return true;
                    })
                    .ToList();
                foreach (var req in toEnqueue) _queue.Add(req);
                if (toEnqueue.Count > 0) _ = PersistQueueAsync();
            }
            // Fire-and-forget outside the lock. Only kick the loop when the resume
            // path did NOT take the active slot — otherwise DequeueNextAsync's
            // _active is null guard would let a second StartDownload race the resume.
            if (resumeRow is null && toEnqueue.Count > 0)
            {
                _ = DequeueNextAsync();
            }
            _logger.Information("OfflineDownloadCoordinator", $"initialized rows={rows.Count} autoResumePending={autoResumePending}");
        }
        catch (Exception ex)
        {
            // Initialization failure must not crash the app; the UI shows
            // an empty state and the user can retry by clicking Download
            // again. Diagnostic sink only (matches JsonOfflineDownloadStore
            // / LibraryMetadataStore convention).
            _logger.Warning("OfflineDownloadCoordinator", $"initialize failed error={ex.GetType().Name}", ex);
        }
        finally
        {
            // W06.2 review-fix #1: release the gate so EnqueueAsync can proceed.
            _initializedTcs.TrySetResult();
        }
    }

    // W10.26: reconcile the saved checkpoint with the files on disk before
    // restoring its row. Mirrors macOS reconciledState
    // (OfflineDownloadManager.swift:545-623): a process that dies mid-write
    // leaves the .torrserve-part ahead of or behind the last checkpoint
    // save, so the partial's actual length is the resume position. A
    // complete partial or an already-promoted destination is finalized as
    // Completed instead of being resumed past EOF or shown as Failed. An
    // incomplete partial is restored as Paused (Silicon returns .paused);
    // InitializeAsync decides whether to auto-resume from the exit flag.
    private async Task<OfflineDownloadSnapshot> ReconcileCheckpointAsync(OfflineDownloadCheckpoint checkpoint)
    {
        var request = checkpoint.Request;
        var partialPath = request.PartialFilePath;
        var destinationPath = request.DestinationPath;
        var expectedLength = request.ExpectedLength;

        var partialExists = File.Exists(partialPath);
        long partialSize = 0;
        if (partialExists)
        {
            try { partialSize = new FileInfo(partialPath).Length; }
            catch (Exception ex)
            {
                _logger.Warning("OfflineDownloadCoordinator", $"partial size probe failed error={ex.GetType().Name}", ex);
            }
        }

        if (!partialExists)
        {
            if (File.Exists(destinationPath))
            {
                if (checkpoint.StreamFinalized && IsExpectedFileLength(destinationPath, expectedLength))
                {
                    // Never trust a stored Verified marker after a restart:
                    // piece hashes are checked again against the file on disk.
                    var destinationVerification = await VerifyContentAsync(request, destinationPath, _shutdownCts.Token).ConfigureAwait(false);
                    if (destinationVerification.Status == OfflineContentVerification.Failed)
                    {
                        return FailedCheckpointRow(checkpoint, ContentVerificationFailedMessage(), OfflineContentVerification.Failed);
                    }
                    var destinationTicks = destinationVerification.Status == OfflineContentVerification.Verified
                        ? TryGetLastWriteTimeUtcTicks(destinationPath)
                        : null;
                    return await CompletedFromCheckpointAsync(checkpoint, expectedLength, destinationVerification, destinationTicks).ConfigureAwait(false);
                }
                return FailedCheckpointRow(checkpoint,
                    checkpoint.StreamFinalized
                        ? Localization.Loc.Get("OfflineDownload.Error.DestinationMismatch", "Previous session ended unexpectedly; the destination file does not match the expected size.")
                        : FinalizationUnconfirmed());
            }
            if (checkpoint.BytesWritten != 0)
            {
                return FailedCheckpointRow(checkpoint,
                    Localization.Loc.Get("OfflineDownload.Error.PartialMissingPrevious", "Previous session ended unexpectedly; the saved partial download is missing."));
            }
        }
        else if (expectedLength > 0 && partialSize == expectedLength)
        {
            if (!checkpoint.StreamFinalized)
            {
                return FailedCheckpointRow(checkpoint, FinalizationUnconfirmed());
            }
            var partialVerification = await VerifyContentAsync(request, partialPath, _shutdownCts.Token).ConfigureAwait(false);
            if (partialVerification.Status == OfflineContentVerification.Failed)
            {
                return FailedCheckpointRow(checkpoint, ContentVerificationFailedMessage(), OfflineContentVerification.Failed);
            }
            var partialTicks = partialVerification.Status == OfflineContentVerification.Verified
                ? TryGetLastWriteTimeUtcTicks(partialPath)
                : null;
            try
            {
                File.Move(partialPath, destinationPath, overwrite: false);
            }
            catch (Exception ex)
            {
                _logger.Warning("OfflineDownloadCoordinator", $"finalize completed partial failed error={ex.GetType().Name}", ex);
                return FailedCheckpointRow(checkpoint, ex.Message);
            }
            return await CompletedFromCheckpointAsync(checkpoint, partialSize, partialVerification, partialTicks).ConfigureAwait(false);
        }
        else if (expectedLength > 0 && partialSize > expectedLength)
        {
            return FailedCheckpointRow(checkpoint,
                Localization.Loc.Get("OfflineDownload.Error.PartialLarger", "Previous session ended unexpectedly; partial file is larger than the expected file."));
        }

        if (partialExists && partialSize > 0 && string.IsNullOrEmpty(checkpoint.StreamIdentity.EntityTag))
        {
            // Legacy checkpoint written before SP-24 never captured an ETag,
            // so the HTTP contract cannot resume it. Drop the partial and
            // restart from byte 0 instead of failing the resume forever.
            TryDeletePartial(partialPath);
            partialSize = 0;
        }

        var reconciled = partialSize == checkpoint.BytesWritten
            ? checkpoint
            : new OfflineDownloadCheckpoint(request, checkpoint.StreamIdentity, BytesWritten: partialSize);
        if (!ReferenceEquals(reconciled, checkpoint))
        {
            try
            {
                await _store.SaveCheckpointAsync(reconciled, _shutdownCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning("OfflineDownloadCoordinator", $"reconciled checkpoint save failed error={ex.GetType().Name}", ex);
            }
        }
        return new OfflineDownloadSnapshot(
            Status: OfflineDownloadStatus.Paused,
            Request: request,
            Checkpoint: reconciled,
            Progress: new OfflineDownloadProgress(
                destinationPath,
                partialSize,
                Math.Max(expectedLength, partialSize)));
    }

    private static OfflineDownloadSnapshot FailedCheckpointRow(
        OfflineDownloadCheckpoint checkpoint,
        string error,
        OfflineContentVerification contentVerification = OfflineContentVerification.Unverified)
        => new(
            Status: OfflineDownloadStatus.Failed,
            Request: checkpoint.Request,
            Checkpoint: checkpoint,
            Error: error,
            ContentVerification: contentVerification);

    private static string FinalizationUnconfirmed()
        => Localization.Loc.Get(
            "OfflineDownload.Error.FinalizationUnconfirmed",
            "Previous session ended before the download was finalized. Existing files were left untouched.");

    private static bool IsExpectedFileLength(string path, long expectedLength)
    {
        try
        {
            var length = new FileInfo(path).Length;
            return expectedLength <= 0 || length == expectedLength;
        }
        catch
        {
            return false;
        }
    }

    // Records a completion that happened before the last session ended and
    // clears the checkpoint. Soft-fails like the in-loop completion path so
    // a write hiccup never hides a Completed row this session.
    private async Task<OfflineDownloadSnapshot> CompletedFromCheckpointAsync(
        OfflineDownloadCheckpoint checkpoint,
        long completedLength,
        TorrentContentVerificationResult verification,
        long? verifiedLastWriteTimeUtcTicks)
    {
        var request = checkpoint.Request;
        var verified = verification.Status == OfflineContentVerification.Verified;
        var record = new OfflineDownloadRecord(
            SourceUrl: request.SourceUrl,
            DestinationPath: JsonOfflineDownloadStore.NormalizePath(request.DestinationPath),
            ExpectedLength: completedLength > 0 ? completedLength : request.ExpectedLength,
            CompletedAt: DateTimeOffset.UtcNow,
            Media: request.Media,
            TorrentFilePath: request.TorrentFilePath,
            ContentVerification: verification.Status,
            VerifiedFileLength: verified ? completedLength : null,
            VerifiedLastWriteTimeUtcTicks: verified ? verifiedLastWriteTimeUtcTicks : null);
        try
        {
            await _store.AppendHistoryAsync(record, _shutdownCts.Token).ConfigureAwait(false);
            await _store.SaveCheckpointAsync(null, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"checkpoint completion record failed error={ex.GetType().Name}", ex);
        }
        return BuildHistoryRow(record);
    }

    private static OfflineDownloadSnapshot BuildHistoryRow(OfflineDownloadRecord record)
        => new(
            Status: OfflineDownloadStatus.Completed,
            // OD-1: record.ExpectedLength null means a legacy record without
            // the field; forward that as HasExpectedLength=false so the row
            // keeps the legacy availability rule while explicit 0 stays known.
            Request: new OfflineDownloadRequest(
                SourceUrl: record.SourceUrl,
                DestinationPath: record.DestinationPath,
                ExpectedLength: record.ExpectedLength ?? 0,
                Media: record.Media,
                HasExpectedLength: record.ExpectedLength.HasValue,
                TorrentFilePath: record.TorrentFilePath),
            CompletedPath: record.DestinationPath,
            CompletedAt: record.CompletedAt,
            ContentVerification: ResolveHistoryVerification(record));

    // R-25 A0: a persisted Verified value is re-trusted only while the file
    // still has the exact length and last-write UTC ticks recorded at
    // verification time; any drift downgrades the row to Unverified.
    private static OfflineContentVerification ResolveHistoryVerification(OfflineDownloadRecord record)
    {
        if (record.ContentVerification != OfflineContentVerification.Verified)
            return record.ContentVerification ?? OfflineContentVerification.Unverified;
        try
        {
            var info = new FileInfo(record.DestinationPath);
            if (!info.Exists
                || record.VerifiedFileLength != info.Length
                || record.VerifiedLastWriteTimeUtcTicks != info.LastWriteTimeUtc.Ticks)
                return OfflineContentVerification.Unverified;
            return OfflineContentVerification.Verified;
        }
        catch
        {
            return OfflineContentVerification.Unverified;
        }
    }

    private async Task<TorrentContentVerificationResult> VerifyContentAsync(
        OfflineDownloadRequest request,
        string localFilePath,
        CancellationToken cancellationToken)
    {
        if (_metadataStore is null
            || string.IsNullOrWhiteSpace(request.Media?.TorrentHash)
            || string.IsNullOrWhiteSpace(request.TorrentFilePath)
            || !request.HasExpectedLength
            || request.ExpectedLength <= 0)
        {
            return new(OfflineContentVerification.Unverified, "verification-inputs-missing");
        }
        TorrentMetainfo? metadata;
        try
        {
            metadata = await _metadataStore.LoadAsync(request.Media!.TorrentHash, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"metadata load failed error={ex.GetType().Name}", ex);
            return new(OfflineContentVerification.Unverified, "metadata-read-error");
        }
        if (metadata is null)
            return new(OfflineContentVerification.Unverified, "metadata-missing");
        return await TorrentContentValidator.VerifyFileAsync(
            metadata,
            request.Media!.TorrentHash,
            request.TorrentFilePath,
            request.ExpectedLength,
            localFilePath,
            cancellationToken).ConfigureAwait(false);
    }

    private static long? TryGetLastWriteTimeUtcTicks(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.LastWriteTimeUtc.Ticks : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ContentVerificationFailedMessage()
        => Localization.Loc.Get(
            "OfflineDownload.Error.ContentVerificationFailed",
            "Downloaded content failed torrent piece verification. The corrupt partial file was removed; retry to download again.");

    private sealed class ContentVerificationFailedException : Exception
    {
        public ContentVerificationFailedException(TorrentContentVerificationResult result)
            : base(result.ReasonCode + (result.Detail is null ? string.Empty : " " + result.Detail))
        {
        }
    }

    public async Task<OfflineDownloadSnapshot> EnqueueAsync(OfflineDownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        // W06.2 review-fix #1: gate EnqueueAsync until InitializeAsync completes,
        // so we don't race the recovery loop's Rows.Add and have our row wiped
        // by an in-flight Rows.Clear().
        await _initializedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        OfflineDownloadSnapshot snapshot;
        bool shouldStart;
        string key;
        lock (_stateLock)
        {
            // W06.2 review-fix #1: dedup by DestinationPath. If the same
            // (hash, fileIndex) is already queued/active, return the existing
            // snapshot without creating a duplicate.
            // LIB-4: a Cancelled/Failed row is a dead entry, not a live
            // download. Returning its snapshot here silently swallowed the
            // second Download click after Cancel — the row stayed Cancelled
            // and nothing was ever queued. Those rows are dropped below so
            // the fresh attempt can start; live rows still dedupe.
            // N-01: the live row may own a " (2)" suffixed destination chosen
            // by an earlier collision, so match the whole {id}_ family.
            foreach (var existingRow in Rows)
            {
                if (existingRow.Snapshot is not { } existingSnapshot) continue;
                var existingDestination = existingSnapshot.Request?.DestinationPath;
                if (string.IsNullOrEmpty(existingDestination)) continue;
                if (!SafeFileName.BelongsToDestinationFamily(request.DestinationPath, existingDestination)) continue;
                if (existingSnapshot.Status is not (OfflineDownloadStatus.Cancelled or OfflineDownloadStatus.Failed))
                {
                    return existingSnapshot;
                }
            }

            // N-01 concurrency: a just-enqueued request enters _queue before
            // its row lands on the dispatcher, and StartDownload then moves it
            // to _active. Treat those as live for dedup too so two concurrent
            // EnqueueAsync calls for the same file never create a suffixed
            // duplicate download.
            foreach (var queued in _queue)
            {
                if (SafeFileName.BelongsToDestinationFamily(request.DestinationPath, queued.DestinationPath))
                {
                    return new OfflineDownloadSnapshot(OfflineDownloadStatus.Queued, Request: queued);
                }
            }
            if (_active is { Request: { } activeRequest }
                && SafeFileName.BelongsToDestinationFamily(request.DestinationPath, activeRequest.DestinationPath))
            {
                return new OfflineDownloadSnapshot(OfflineDownloadStatus.Downloading, Request: activeRequest, Checkpoint: _active);
            }

            // N-01: never reuse a destination that already exists on disk, a
            // foreign .torrserve-part or a path owned by another live request.
            request = ResolveAvailableRequestLocked(request);
            key = request.DestinationPath;

            _queue.Add(request);
            _ = PersistQueueAsync();
            if (_active is null)
            {
                shouldStart = true;
                snapshot = new OfflineDownloadSnapshot(OfflineDownloadStatus.Preparing, Request: request);
            }
            else
            {
                shouldStart = false;
                snapshot = new OfflineDownloadSnapshot(OfflineDownloadStatus.Queued, Request: request);
            }
        }

        var row = Wrap(snapshot);
        await RunOnDispatcherAsync(() =>
        {
            // LIB-4: drop a stale Cancelled/Failed row for this destination
            // before adding the fresh one, so re-Download after Cancel never
            // leaves a duplicate row behind.
            for (var i = Rows.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(Rows[i].Snapshot?.Request?.DestinationPath, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (Rows[i].Status is OfflineDownloadStatus.Cancelled or OfflineDownloadStatus.Failed) Rows.RemoveAt(i);
            }
            Rows.Add(row);
        }).ConfigureAwait(false);

        if (shouldStart)
        {
            StartDownload(request, checkpoint: null);
        }
        return snapshot;
    }

    // F-02 / N-01: caller holds _stateLock. Picks the preferred destination
    // when it is free; otherwise a deterministic " (2)"…" (9999)" suffix that
    // does not collide with disk state or another live request/row.
    private OfflineDownloadRequest ResolveAvailableRequestLocked(OfflineDownloadRequest request)
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_active?.Request.DestinationPath is { Length: > 0 } activePath) occupied.Add(activePath);
        foreach (var queued in _queue) occupied.Add(queued.DestinationPath);
        foreach (var row in Rows)
        {
            if (row.Request is not { } rowRequest) continue;
            if (row.Status is OfflineDownloadStatus.Cancelled or OfflineDownloadStatus.Failed) continue;
            occupied.Add(rowRequest.DestinationPath);
        }

        var directory = Path.GetDirectoryName(request.DestinationPath) ?? string.Empty;
        var fileName = Path.GetFileName(request.DestinationPath);
        var resolved = SafeFileName.ResolveAvailableDestination(directory, fileName, occupied);
        return string.Equals(resolved, request.DestinationPath, StringComparison.Ordinal)
            ? request
            : request with { DestinationPath = resolved };
    }

    public async Task CancelAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(destinationPath)) return;
        bool wasActive;
        lock (_stateLock)
        {
            wasActive = _active?.Request.DestinationPath == destinationPath;
            // Drop from queue if queued (case-insensitive match on Windows paths).
            var queuedIdx = _queue.FindIndex(r => string.Equals(r.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase));
            if (queuedIdx >= 0)
            {
                _queue.RemoveAt(queuedIdx);
                _ = PersistQueueAsync();
            }
        }

        if (wasActive)
        {
            await SetAutoResumeAsync(false).ConfigureAwait(false);
            try { _activeCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        else
        {
            // Cancelling a queued entry: remove its row now (the active
            // path is handled inside the loop's OperationCanceledException).
            await UpdateSnapshotForDestinationAsync(destinationPath, status: OfflineDownloadStatus.Cancelled).ConfigureAwait(false);
        }
    }

    // LIB-2-rf1: pause an active download. No-op if no row is currently
    // .Downloading for the given path (mirrors macOS guard at
    // OfflineDownloadManager.swift:344-348). Sets the row to .Pausing
    // first so the UI can show the transitional caption, then signals
    // _activePauseCts so the recv-loop's pauseCt.ThrowIfCancellationRequested
    // throws and the new pause-catch clause flips the row to .Paused +
    // persists the checkpoint + releases _active. The .torrserve-part
    // is preserved on disk — Resume picks up via HTTP Range.
    public async Task PauseAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(destinationPath)) return;
        OfflineDownloadCheckpoint? activeCheckpoint;
        bool isActive;
        lock (_stateLock)
        {
            isActive = _active?.Request.DestinationPath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase) == true
                && _activeCts is { IsCancellationRequested: false };
            activeCheckpoint = _active;
        }
        if (!isActive || activeCheckpoint is null) return;
        await UpdateSnapshotForDestinationAsync(
            destinationPath,
            status: OfflineDownloadStatus.Pausing,
            progress: new OfflineDownloadProgress(destinationPath, activeCheckpoint.BytesWritten, activeCheckpoint.Request.ExpectedLength),
            checkpoint: activeCheckpoint).ConfigureAwait(false);
        // Manual pause must stay Paused across relaunch (Silicon autoResumeKey
        // = false), unlike the exit-pause path below.
        await SetAutoResumeAsync(false).ConfigureAwait(false);
        try { _activePauseCts?.Cancel(); } catch (ObjectDisposedException) { }
        // The recv-loop's pause-catch clause does the rest: persists
        // checkpoint with the latest bytesWritten, flips status to .Paused,
        // releases _active so Resume can re-acquire.
    }

    /// <summary>SP-26 / SP-32: true while a download loop owns the single active slot.</summary>
    public bool HasActiveDownload
    {
        get { lock (_stateLock) return _active is not null; }
    }

    /// <summary>
    /// SP-58 / SP-23 / B-REL-11: suspend the active download through the
    /// pause path (checkpoint + partial preserved) with auto-resume pending on
    /// the next launch, and wait up to <paramref name="timeout"/> for the loop
    /// to finish its checkpoint write. Never disposes the coordinator: Dispose
    /// cancels _shutdownCts, which trips the cancel-catch and deletes the
    /// partial. Returns false when the bounded wait expired; the partial's
    /// actual length is reconciled on relaunch either way.
    /// </summary>
    public async Task<bool> PauseForShutdownAsync(TimeSpan timeout)
    {
        Task? loop;
        lock (_stateLock)
        {
            if (_active is null || _activeLoop is null) return true;
            loop = _activeLoop;
        }
        // Persist the flag before cancelling so an exit right after the
        // cancel still auto-resumes on the next launch.
        await SetAutoResumeAsync(true).ConfigureAwait(false);
        lock (_stateLock)
        {
            try { _activePauseCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        try
        {
            await loop.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"shutdown pause timed out after {timeout.TotalSeconds:0.#}s");
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"shutdown pause wait failed error={ex.GetType().Name}", ex);
            return false;
        }
    }

    // LIB-2-rf1: resume a paused download. No-op if no row is .Paused
    // (mirrors OfflineDownloadManager.swift:357-362) or if another
    // download is active (single-active invariant). Validates the
    // .torrserve-part on disk — if it's missing or its size does not
    // match the persisted checkpoint.BytesWritten, the row is marked
    // .Failed (cold-start reconciliation in ReconcileCheckpointAsync uses
    // the partial size as truth instead). On success the row is replaced with
    // a .Resuming snapshot and StartDownload is invoked with the
    // checkpoint — same path used by cold-start recovery.
    public async Task ResumeAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(destinationPath)) return;
        OfflineDownloadRequest? request;
        OfflineDownloadCheckpoint? checkpoint;
        lock (_stateLock)
        {
            var paused = Rows.FirstOrDefault(r => r.Status == OfflineDownloadStatus.Paused
                && r.Request?.DestinationPath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase) == true);
            if (paused?.Request is null || paused.Checkpoint is null) return;
            if (_active is not null) return;   // single-active invariant
            request = paused.Request;
            checkpoint = paused.Checkpoint;
        }
        if (request is null || checkpoint is null) return;
        if (checkpoint.BytesWritten > 0 && string.IsNullOrEmpty(checkpoint.StreamIdentity.EntityTag))
        {
            // Legacy pre-SP-24 checkpoint has no strong ETag; the HTTP contract
            // cannot validate a 206 for it, so restart from byte 0.
            TryDeletePartial(request.PartialFilePath);
            await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
            checkpoint = null;
        }
        if (checkpoint is not null && checkpoint.BytesWritten > 0)
        {
            if (!File.Exists(request.PartialFilePath))
            {
                await UpdateSnapshotForDestinationAsync(
                    destinationPath,
                    status: OfflineDownloadStatus.Failed,
                    checkpoint: checkpoint,
                    error: Localization.Loc.Get("OfflineDownload.Error.PartialMissing", "Partial file is missing on disk. Retry the download to start over.")).ConfigureAwait(false);
                await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            var partialSize = new FileInfo(request.PartialFilePath).Length;
            if (partialSize != checkpoint.BytesWritten)
            {
                await UpdateSnapshotForDestinationAsync(
                    destinationPath,
                    status: OfflineDownloadStatus.Failed,
                    checkpoint: checkpoint,
                    error: Localization.Loc.Format("OfflineDownload.Error.CheckpointMismatch", "Partial file size ({0}) does not match checkpoint ({1}). Retry the download to start over.", partialSize, checkpoint.BytesWritten)).ConfigureAwait(false);
                await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        await SetAutoResumeAsync(false).ConfigureAwait(false);
        await ReplaceRowAsync(destinationPath,
            Wrap(new OfflineDownloadSnapshot(
                Status: OfflineDownloadStatus.Resuming,
                Request: request,
                Checkpoint: checkpoint,
                Progress: new OfflineDownloadProgress(destinationPath, checkpoint?.BytesWritten ?? 0, request.ExpectedLength)))).ConfigureAwait(false);
        StartDownload(request, checkpoint);
    }

    public async Task RetryAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(destinationPath)) return;

        OfflineDownloadRequest? toRequeue = null;
        OfflineDownloadCheckpoint? failedCheckpoint = null;
        lock (_stateLock)
        {
            // Prefer the request from the current checkpoint if it matches.
            if (_active?.Request.DestinationPath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase) == true)
            {
                toRequeue = _active.Request;
            }
            // Otherwise scan history for a matching Completed record.
            if (toRequeue is null)
            {
                var historyRow = Rows.FirstOrDefault(r =>
                    r.Status == OfflineDownloadStatus.Completed &&
                    r.CompletedPath?.Equals(destinationPath, StringComparison.OrdinalIgnoreCase) == true);
                if (historyRow?.Request is not null)
                {
                    toRequeue = historyRow.Request;
                }
            }
            // Otherwise scan failed/cancelled rows for the request.
            if (toRequeue is null)
            {
                var failRow = Rows.FirstOrDefault(r =>
                    (r.Status == OfflineDownloadStatus.Failed || r.Status == OfflineDownloadStatus.Cancelled) &&
                    r.Request?.DestinationPath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase) == true);
                toRequeue = failRow?.Request;
                failedCheckpoint = failRow?.Checkpoint;
            }
        }
        if (toRequeue is null) return;

        // A-NEW-04 / SP-28: mirror Silicon resume() from a Failed row. Retry
        // resumes from the kept checkpoint when the partial on disk still
        // matches it and a strong ETag is present; otherwise wipe and restart.
        var resumeCheckpoint = failedCheckpoint is not null
            && failedCheckpoint.BytesWritten > 0
            && failedCheckpoint.BytesWritten < toRequeue.ExpectedLength
            && !string.IsNullOrEmpty(failedCheckpoint.StreamIdentity.EntityTag)
            && PartialLengthOrZero(toRequeue.PartialFilePath) == failedCheckpoint.BytesWritten
                ? failedCheckpoint
                : null;
        if (resumeCheckpoint is null)
        {
            // Clear checkpoint + delete any partial from the prior attempt.
            await _store.SaveCheckpointAsync(null, cancellationToken).ConfigureAwait(false);
            TryDeletePartial(toRequeue.PartialFilePath);
        }
        await SetAutoResumeAsync(false).ConfigureAwait(false);

        // S-F: drop any matching history record before re-queueing. Mirrors
        // RemoveAsync (L418-436) — read-modify-write through LoadHistoryAsync +
        // SaveHistoryAsync, soft-fail on IO. Without this, a Retry that
        // completes successfully leaves the prior Completed entry in history
        // and AppendHistoryAsync (now deduped) replaces it, but a prior-build
        // history file can still carry a stale duplicate pointing at a path
        // the user has since moved.
        try
        {
            var history = await _store.LoadHistoryAsync(_shutdownCts.Token).ConfigureAwait(false);
            var filtered = history
                .Where(r => !string.Equals(r.DestinationPath, toRequeue.DestinationPath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (filtered.Count != history.Count)
            {
                await _store.SaveHistoryAsync(filtered, _shutdownCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"history drop on retry failed error={ex.GetType().Name}", ex);
        }

        // Replace the failed/cancelled row with a new queued/resuming snapshot,
        // then append to the queue and start.
        var replacement = resumeCheckpoint is null
            ? Wrap(new OfflineDownloadSnapshot(OfflineDownloadStatus.Queued, Request: toRequeue))
            : Wrap(new OfflineDownloadSnapshot(
                OfflineDownloadStatus.Resuming,
                Request: toRequeue,
                Checkpoint: resumeCheckpoint,
                Progress: new OfflineDownloadProgress(toRequeue.DestinationPath, resumeCheckpoint.BytesWritten, toRequeue.ExpectedLength)));
        await ReplaceRowAsync(destinationPath, replacement).ConfigureAwait(false);

        bool shouldStart;
        lock (_stateLock)
        {
            _queue.Add(toRequeue);
            _ = PersistQueueAsync();
            shouldStart = _active is null;
        }
        if (shouldStart) StartDownload(toRequeue, resumeCheckpoint);
    }

    /// <summary>
    /// S-F: Remove a completed / failed / cancelled offline-download entry.
    /// Sends the local file to the Recycle Bin (macOS parity — macOS calls
    /// <c>NSWorkspace.activateFileViewerSelecting</c> after the row is
    /// hidden, but Windows-side the row IS the affordance and the bin is
    /// the recovery path). Drops the matching history record so a restart
    /// does not reload the row.
    ///
    /// macOS parity contract (mirrors <c>TorrServe-Silicon</c> v2.10.1):
    ///   * an active download cannot be removed (guard below);
    ///   * the file (if present) goes to the Recycle Bin, never a hard delete;
    ///   * on recycle failure we keep BOTH the file and the history record —
    ///     losing either would silently destroy user data, which is the
    ///     exact thing macOS refuses to do by showing the trash animation;
    ///   * if the file is already absent, the history record and row are
    ///     dropped without a recycle attempt (the record has no meaning).
    ///
    /// The <paramref name="confirmed"/> gate is enforced here, not just at
    /// the UI layer: the service path MUST refuse a programmatic
    /// unconfirmed Remove so a future caller cannot bypass the two-step
    /// confirm strip. The two callers wired through the UI pass
    /// <c>confirmed: true</c> (see <see cref="OfflineDownloader.RemoveAsync"/>
    /// and <see cref="OfflineViewModel.ConfirmRemoveAsync"/>); the
    /// unconfirmed overload is reserved for the first-click handler in
    /// the future if it ever short-circuits to the service.
    /// </summary>
    public async Task RemoveAsync(string destinationPath, CancellationToken cancellationToken = default, bool confirmed = false)
    {
        if (string.IsNullOrEmpty(destinationPath)) return;

        // S-F: enforce the confirm gate at the service boundary. macOS
        // shows a Confirm dialog; on Windows the two-step strip lives in
        // the View, but a service-level check is the only durable guard
        // against a future programmatic caller skipping the View.
        if (!confirmed) return;

        lock (_stateLock)
        {
            if (_active?.Request.DestinationPath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase) == true)
            {
                // Refuse to remove an active download; user must cancel
                // first. Matches the contract on IOfflineDownloader.
                return;
            }
        }

        // S-F: send the destination file to the Recycle Bin (macOS
        // parity — NSWorkspace trash semantics). OnlyErrorDialogs keeps
        // the UI silent on the happy path. If the file is already gone
        // (user deleted it manually, AV cleaned it, etc.) we drop the
        // history record without a recycle attempt — the record has no
        // meaning once the file is gone. If the file IS present and the
        // recycle throws, we keep BOTH the file and the history record
        // so the user can retry or recover manually.
        var filePresent = File.Exists(destinationPath);
        var recycleSucceeded = true;
        if (filePresent)
        {
            try
            {
                FileSystem.DeleteFile(destinationPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex)
            {
                recycleSucceeded = false;
                _logger.Warning("OfflineDownloadCoordinator", $"failed to recycle file={Path.GetFileName(destinationPath)} error={ex.GetType().Name}", ex);
            }
        }
        if (filePresent && !recycleSucceeded)
        {
            // macOS parity: a failed move-to-trash must not destroy the
            // history entry. The user can retry the Remove, fix the lock,
            // or recover the file by hand. Skip both the history rewrite
            // and the row removal so the entry remains visible.
            return;
        }

        // S-F: drop the matching history record so a restart does not
        // reload the row. macOS parity — the local file has been moved to
        // the Recycle Bin (or was already absent); the record is no
        // longer meaningful. A stale / locked history file must not
        // block the in-memory row removal that follows, so the
        // read-modify-write is a soft-fail (Debug.WriteLine only) when
        // the IO layer rejects it.
        try
        {
            var history = await _store.LoadHistoryAsync(_shutdownCts.Token).ConfigureAwait(false);
            var filtered = history
                .Where(r => !string.Equals(r.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (filtered.Count != history.Count)
            {
                await _store.SaveHistoryAsync(filtered, _shutdownCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"history drop on remove failed error={ex.GetType().Name}", ex);
        }

        await RunOnDispatcherAsync(() =>
        {
            for (var i = Rows.Count - 1; i >= 0; i--)
            {
                if (string.Equals(Rows[i].CompletedPath, destinationPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Rows[i].Request?.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (Rows[i].Status == OfflineDownloadStatus.Completed)
                    {
                        Rows.RemoveAt(i);
                    }
                    else if (Rows[i].Status is OfflineDownloadStatus.Failed or OfflineDownloadStatus.Cancelled)
                    {
                        Rows.RemoveAt(i);
                    }
                    break;
                }
            }
        }).ConfigureAwait(false);
    }

    // rf3: mirror of LibraryViewModel.cs:1715-1730. The fresh-enqueue path
    // already enforces this in the VM; StartDownload is the single funnel
    // for InitializeAsync resume (L142), EnqueueAsync (L244), RetryAsync
    // (L327), and DequeueNextAsync (L519). Default path is intentionally
    // exempt (first-run setup needs to create the chain).
    private bool TryEnsureConfiguredRootExists(out string? configuredRoot)
    {
        configuredRoot = null;
        try
        {
            if (!OfflineDownloadSettings.IsConfigured(_appSettingsStore)) return true;
            var root = OfflineDownloadSettings.GetConfiguredRoot(_appSettingsStore);
            if (string.IsNullOrWhiteSpace(root)) return true;
            configuredRoot = root;
            if (System.IO.Directory.Exists(root)) return true;
            return false; // missing
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"configured-root probe failed error={ex.GetType().Name}", ex);
            return true; // treat probe failure as "no override" (matches rf2 defensive behaviour)
        }
    }

    private static string BuildConfiguredRootError(string? configuredRoot)
        => Localization.Loc.Format(
            "OfflineDownload.Error.ConfiguredRootMissing",
            "the configured downloads folder does not exist.\n\nPath: {0}\n\nOpen Settings → Downloads to choose a different folder, or click Reset to use the default location.",
            configuredRoot ?? Localization.Loc.Get("OfflineDownload.Error.NotConfigured", "(not configured)"));

    private void StartDownload(OfflineDownloadRequest request, OfflineDownloadCheckpoint? checkpoint)
    {
        // rf3: configured-root pre-check. Runs BEFORE we touch the file
        // system so a renamed configured folder cannot be silently recreated
        // by Directory.CreateDirectory inside RunDownloadAsync:407. On miss:
        // mark the row Failed, clear checkpoint, delete partial, drain the
        // queue. Do NOT throw — three of the four StartDownload callers
        // are fire-and-forget and have no caller to catch.
        if (!TryEnsureConfiguredRootExists(out var missingRoot))
        {
            _ = OnConfiguredRootMissingAsync(request, missingRoot);
            return;
        }

        OfflineDownloadCheckpoint? active;
        CancellationTokenSource cts;
        CancellationTokenSource pauseCts;
        lock (_stateLock)
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _activeCts = cts;
            // LIB-2-rf1: independent pause CTS. Recv-loop checks this between
            // reads so a Pause click flips status to .Pausing then .Paused
            // without touching the cancel CTS (which would still delete the
            // partial via the existing cancel-catch).
            pauseCts = new CancellationTokenSource();
            _activePauseCts = pauseCts;
            active = new OfflineDownloadCheckpoint(
                Request: request,
                StreamIdentity: new OfflineDownloadStreamIdentity(
                    ContentLength: checkpoint?.StreamIdentity.ContentLength ?? request.ExpectedLength,
                    EntityTag: checkpoint?.StreamIdentity.EntityTag ?? string.Empty),
                BytesWritten: checkpoint?.BytesWritten ?? 0);
            // S-F rf7: a started request must not stay in _queue — otherwise
            // DequeueNextAsync pops it after completion and re-downloads.
            var queuedIdx = _queue.FindIndex(r => string.Equals(r.DestinationPath, request.DestinationPath, StringComparison.OrdinalIgnoreCase));
            if (queuedIdx >= 0)
            {
                _queue.RemoveAt(queuedIdx);
                _ = PersistQueueAsync();
            }
            _active = active;
            _activeLoop = Task.Run(() => RunDownloadAsync(request, active, cts.Token, pauseCts.Token));
        }

        _ = _store.SaveCheckpointAsync(active, _shutdownCts.Token);

        // Promote the matching row (Queued / Resuming) to Downloading.
        _ = UpdateSnapshotForDestinationAsync(request.DestinationPath, status: OfflineDownloadStatus.Downloading);
    }

    // rf3: row-level recovery when configured root is missing. Mirrors the
    // existing catch blocks at L490-499. Does not throw — the caller is
    // private and any UI feedback flows through the row.Error text on
    // OfflinePage.xaml (StatusText → "Failed: {Error}" at OfflineDownloadRow.cs:107).
    private async Task OnConfiguredRootMissingAsync(OfflineDownloadRequest request, string? configuredRoot)
    {
        try
        {
            TryDeletePartial(request.PartialFilePath);
            await _store.SaveCheckpointAsync(null, _shutdownCts.Token).ConfigureAwait(false);
            await UpdateSnapshotForDestinationAsync(
                request.DestinationPath,
                status: OfflineDownloadStatus.Failed,
                error: BuildConfiguredRootError(configuredRoot)).ConfigureAwait(false);

            // Release the active slot so the next queued row can drain.
            lock (_stateLock) _active = null;
            await DequeueNextAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"configured-root missing callback failed error={ex.GetType().Name}", ex);
        }
    }

    private async Task RunDownloadAsync(OfflineDownloadRequest request, OfflineDownloadCheckpoint checkpoint, CancellationToken ct, CancellationToken pauseCt)
    {
        long resumeOffset = checkpoint.BytesWritten;
        _logger.Information("OfflineDownloadCoordinator", $"download start file={Path.GetFileName(request.DestinationPath)} resumeOffset={resumeOffset}");
        long expectedLength = request.ExpectedLength;
        long bytesWritten = resumeOffset;
        OfflineDownloadStreamIdentity? identity = resumeOffset > 0 ? checkpoint.StreamIdentity : null;
        var tempPath = request.PartialFilePath;
        // N-01: true once this attempt owns the .torrserve-part on disk (an
        // existing checkpointed partial being resumed, or a fresh partial this
        // attempt created). Failure/cancel cleanup must never delete a file
        // this attempt did not create.
        var ownsPartial = resumeOffset > 0;
        // SP-23 / B-REL-11: pause must also interrupt the response-header wait,
        // not only the copy loop. Cancel still drives ct; pause flips the
        // linked token and lands in the pause-catch below.
        using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(ct, pauseCt);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(request.DestinationPath) ?? ".");

            // F-02 / N-01: re-validate destination/partial ownership right
            // before any network or disk write. A destination that appeared
            // after enqueue (external copy, another process, manual file) is
            // never overwritten and a fresh attempt never truncates an
            // existing partial. CreateNew/Open below make the partial check
            // atomic as well.
            if (File.Exists(request.DestinationPath))
                throw new IOException($"The destination file already exists: {request.DestinationPath}");
            if (resumeOffset > 0)
            {
                if (!File.Exists(tempPath))
                    throw new FileNotFoundException($"The partial file is missing: {tempPath}", tempPath);
            }
            else if (File.Exists(tempPath))
            {
                throw new IOException($"The partial file already exists: {tempPath}");
            }

            // Open with HttpCompletionOption.ResponseHeadersRead so we can
            // surface a failure before consuming the body (TorrServer can
            // 5xx if the torrent metadata is incomplete).
            using var requestMessage = new HttpRequestMessage(HttpMethod.Get, request.SourceUrl);
            if (resumeOffset > 0)
            {
                // SP-24: Range + If-Range with the persisted strong ETag. A
                // 200 (server ignored Range), 416, weak/changed ETag or wrong
                // Content-Range/Content-Length fails closed in the contract
                // validator before any byte is appended to the partial.
                requestMessage.Headers.Range = new RangeHeaderValue(resumeOffset, null);
                // Raw header value: Silicon sends the stored ETag verbatim,
                // quoted or not, and the resume contract validates the reply.
                if (!string.IsNullOrEmpty(checkpoint.StreamIdentity.EntityTag))
                    requestMessage.Headers.TryAddWithoutValidation("If-Range", checkpoint.StreamIdentity.EntityTag);
            }
            using var response = await _httpClient.SendAsync(
                requestMessage,
                HttpCompletionOption.ResponseHeadersRead,
                transferCts.Token).ConfigureAwait(false);

            if (resumeOffset > 0)
            {
                _ = OfflineDownloadHttpContract.ValidateResumeResponse(response, resumeOffset, checkpoint.StreamIdentity);
                identity = checkpoint.StreamIdentity;
            }
            else
            {
                identity = OfflineDownloadHttpContract.ValidateInitialResponse(response, request.ExpectedLength);
                // Capture + persist the strong ETag before the first byte so a
                // crash after headers still leaves a resumable checkpoint.
                checkpoint = new OfflineDownloadCheckpoint(request, identity, BytesWritten: 0);
                lock (_stateLock) _active = checkpoint;
                await _store.SaveCheckpointAsync(checkpoint, CancellationToken.None).ConfigureAwait(false);
            }
            expectedLength = identity.ContentLength;

            await using var src = await response.Content.ReadAsStreamAsync(transferCts.Token).ConfigureAwait(false);
            // N-01: CreateNew for a fresh download (fails instead of truncating
            // an existing partial), Open for a resume (never creates a missing
            // partial). FileShare.None keeps other writers out during the copy.
            await using var dst = new FileStream(
                tempPath,
                resumeOffset > 0 ? FileMode.Open : FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);
            ownsPartial = true;
            if (resumeOffset > 0)
            {
                if (dst.Length != resumeOffset)
                    throw new IOException($"The partial file size changed before resume. Expected {resumeOffset} bytes, found {dst.Length}.");
                dst.Seek(resumeOffset, SeekOrigin.Begin);
            }

            var buffer = new byte[81920];
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), transferCts.Token).ConfigureAwait(false)) > 0)
            {
                // LIB-2-rf1: pause gate. ThrowIfCancellationRequested runs
                // BEFORE the write so we never commit a chunk after a Pause
                // click. The pause-catch clause (below, BEFORE cancel-catch)
                // matches and surfaces .Paused with the partial + checkpoint
                // preserved.
                pauseCt.ThrowIfCancellationRequested();
                // SP-25: never write past the expected length.
                OfflineDownloadHttpContract.EnsureChunkWithinExpectedLength(bytesWritten, read, expectedLength);
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                bytesWritten += read;
                // Persist checkpoint every ~256 KiB so a crash leaves a
                // bounded resume gap. Snapshot is also raised for UI.
                if (bytesWritten - checkpoint.BytesWritten >= 256 * 1024
                    || bytesWritten == expectedLength)
                {
                    var snapshotCheckpoint = new OfflineDownloadCheckpoint(
                        Request: request,
                        StreamIdentity: identity,
                        BytesWritten: bytesWritten);
                    checkpoint = snapshotCheckpoint;
                    lock (_stateLock) _active = snapshotCheckpoint;
                    await _store.SaveCheckpointAsync(snapshotCheckpoint, CancellationToken.None).ConfigureAwait(false);
                    await UpdateSnapshotForDestinationAsync(
                        request.DestinationPath,
                        status: OfflineDownloadStatus.Downloading,
                        progress: new OfflineDownloadProgress(request.DestinationPath, bytesWritten, expectedLength),
                        checkpoint: snapshotCheckpoint).ConfigureAwait(false);
                }
            }
            await dst.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            // Release the source handle before MoveFileEx opens it; FileShare.None
            // would otherwise surface ERROR_SHARING_VIOLATION on the happy path.
            await dst.DisposeAsync().ConfigureAwait(false);

            // SP-25: publish only when exactly the expected bytes arrived.
            OfflineDownloadHttpContract.EnsureCompletedLength(bytesWritten, expectedLength);
            EnsureLocalFileLength(tempPath, expectedLength);

            // R-25 A0 strict: verify the complete partial against captured
            // .torrent piece hashes before finalizing. Size/HTTP/ETag are not
            // evidence. Unverified completes honestly; Failed aborts without
            // moving or keeping a corrupt partial for retry.
            var contentVerification = await VerifyContentAsync(request, tempPath, CancellationToken.None).ConfigureAwait(false);
            if (contentVerification.Status == OfflineContentVerification.Failed)
            {
                throw new ContentVerificationFailedException(contentVerification);
            }
            var contentVerified = contentVerification.Status == OfflineContentVerification.Verified;
            // Stamp the file identity observed immediately after hashing, not
            // after the Move/record write, so a post-validation change cannot
            // inherit a Verified label (R-06 TOCTOU guard).
            var verifiedFileLength = contentVerified ? bytesWritten : (long?)null;
            var verifiedLastWriteTicks = contentVerified ? TryGetLastWriteTimeUtcTicks(tempPath) : null;

            // Persist the clean-EOF finalization marker before moving the file:
            // startup recovery only publishes a full-length partial/destination
            // when this marker exists, never from size alone.
            var finalizedCheckpoint = new OfflineDownloadCheckpoint(
                Request: request,
                StreamIdentity: identity ?? checkpoint.StreamIdentity,
                BytesWritten: bytesWritten,
                StreamFinalized: true,
                ContentVerification: contentVerification.Status,
                VerifiedFileLength: verifiedFileLength,
                VerifiedLastWriteTimeUtcTicks: verifiedLastWriteTicks);
            checkpoint = finalizedCheckpoint;
            lock (_stateLock) _active = finalizedCheckpoint;
            await _store.SaveCheckpointAsync(finalizedCheckpoint, CancellationToken.None).ConfigureAwait(false);

            // N-01: non-overwriting promote — if the destination appeared
            // while the download ran, File.Move throws and the failure path
            // keeps the partial + checkpoint instead of destroying the file.
            File.Move(tempPath, request.DestinationPath, overwrite: false);
            // The finished download must not auto-resume on the next launch.
            await SetAutoResumeAsync(false).ConfigureAwait(false);

            // Record completion. S-F review-fix #2: these two calls are
            // soft-fail — the file is already on disk at the final path,
            // and a history/checkpoint write failure must NOT flip the
            // user-visible row from Completed to Failed. Losing the
            // history record only means the row won't survive restart;
            // the Completed UI state must still appear.
            var completedAt = DateTimeOffset.UtcNow;
            try
            {
                var record = new OfflineDownloadRecord(
                    SourceUrl: request.SourceUrl,
                    DestinationPath: request.DestinationPath,
                    // A-NEW-05: persist the request's expected length, not the
                    // observed byte count (which used to mask a shortfall).
                    ExpectedLength: request.ExpectedLength,
                    CompletedAt: completedAt,
                    Media: request.Media,
                    TorrentFilePath: request.TorrentFilePath,
                    ContentVerification: contentVerification.Status,
                    VerifiedFileLength: verifiedFileLength,
                    VerifiedLastWriteTimeUtcTicks: verifiedLastWriteTicks);
                await _store.AppendHistoryAsync(record, CancellationToken.None).ConfigureAwait(false);
                await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning("OfflineDownloadCoordinator", $"post-move history/checkpoint write failed error={ex.GetType().Name}", ex);
            }

            // S-F review-fix #2: pass the final progress so the in-place
            // Snapshot mutation (UpdateSnapshot) leaves ProgressFraction
            // at 100% for any brief frame before RebuildCompletedRows
            // hides the row. ShowProgress still returns false for
            // Completed (the switch excludes it), so the ProgressBar
            // collapses — this is defense-in-depth.
            _logger.Information("OfflineDownloadCoordinator", $"download completed file={Path.GetFileName(request.DestinationPath)} bytes={bytesWritten}");
            await UpdateSnapshotForDestinationAsync(
                request.DestinationPath,
                status: OfflineDownloadStatus.Completed,
                progress: new OfflineDownloadProgress(request.DestinationPath, bytesWritten, expectedLength),
                completedPath: request.DestinationPath,
                completedAt: completedAt,
                contentVerification: contentVerification.Status).ConfigureAwait(false);

            lock (_stateLock) _active = null;
            await DequeueNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pauseCt.IsCancellationRequested)
        {
            // LIB-2-rf1: pause path. Keep .torrserve-part when any byte was
            // written, persist the final checkpoint so Resume can pick up via
            // HTTP Range, surface .Paused. A pause before the first byte drops
            // the empty partial (Silicon finishPause). Do NOT DequeueNextAsync —
            // _active is released so Resume can re-acquire via
            // StartDownload(checkpoint). C# catch-clause order matches the
            // FIRST matching catch, so this clause MUST come before the
            // cancel-catch below.
            _logger.Information("OfflineDownloadCoordinator", $"download paused file={Path.GetFileName(request.DestinationPath)} bytes={bytesWritten}");
            if (bytesWritten == 0 && ownsPartial) TryDeletePartial(tempPath);
            var pausedCheckpoint = new OfflineDownloadCheckpoint(
                Request: request,
                StreamIdentity: identity ?? checkpoint.StreamIdentity,
                BytesWritten: bytesWritten);
            await _store.SaveCheckpointAsync(pausedCheckpoint, CancellationToken.None).ConfigureAwait(false);
            await UpdateSnapshotForDestinationAsync(
                request.DestinationPath,
                status: OfflineDownloadStatus.Paused,
                checkpoint: pausedCheckpoint,
                progress: new OfflineDownloadProgress(request.DestinationPath, bytesWritten, Math.Max(expectedLength, bytesWritten))).ConfigureAwait(false);
            lock (_stateLock) _active = null;
        }
        catch (OperationCanceledException) when (!pauseCt.IsCancellationRequested)
        {
            _logger.Information("OfflineDownloadCoordinator", $"download cancelled file={Path.GetFileName(request.DestinationPath)} bytes={bytesWritten}");
            if (ownsPartial) TryDeletePartial(tempPath);
            await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
            await UpdateSnapshotForDestinationAsync(request.DestinationPath, status: OfflineDownloadStatus.Cancelled).ConfigureAwait(false);
            lock (_stateLock) _active = null;
            await DequeueNextAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // R-25 A0: a piece-hash mismatch means the full-length partial is
            // corrupt. Never keep it resumable or promote it: drop the partial
            // (when this attempt owns it), clear the checkpoint and fail closed.
            if (ex is ContentVerificationFailedException)
            {
                _logger.Error("OfflineDownloadCoordinator", $"download verification failed file={Path.GetFileName(request.DestinationPath)} error={ex.GetType().Name}", ex);
                if (ownsPartial) TryDeletePartial(tempPath);
                try
                {
                    await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception saveEx)
                {
                    _logger.Warning("OfflineDownloadCoordinator", $"verification-failed checkpoint clear failed error={saveEx.GetType().Name}", saveEx);
                }
                await UpdateSnapshotForDestinationAsync(
                    request.DestinationPath,
                    status: OfflineDownloadStatus.Failed,
                    error: ContentVerificationFailedMessage(),
                    contentVerification: OfflineContentVerification.Failed).ConfigureAwait(false);
                lock (_stateLock) _active = null;
                await DequeueNextAsync().ConfigureAwait(false);
                return;
            }
            // A-NEW-04 / Silicon finishFailure parity: when at least one byte
            // was written (including the resume offset), keep the partial +
            // checkpoint and hand the Failed row to Retry as resumable. A
            // failure before the first byte still removes the partial and
            // clears the checkpoint.
            _logger.Warning("OfflineDownloadCoordinator", $"download failed file={Path.GetFileName(request.DestinationPath)} bytes={bytesWritten} error={ex.GetType().Name}", ex);
            if (bytesWritten > 0)
            {
                var failedCheckpoint = new OfflineDownloadCheckpoint(
                    Request: request,
                    StreamIdentity: identity ?? checkpoint.StreamIdentity,
                    BytesWritten: bytesWritten);
                try
                {
                    await _store.SaveCheckpointAsync(failedCheckpoint, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception saveEx)
                {
                    _logger.Warning("OfflineDownloadCoordinator", $"failed checkpoint save failed error={saveEx.GetType().Name}", saveEx);
                }
                await UpdateSnapshotForDestinationAsync(
                    request.DestinationPath,
                    status: OfflineDownloadStatus.Failed,
                    checkpoint: failedCheckpoint,
                    progress: new OfflineDownloadProgress(request.DestinationPath, bytesWritten, Math.Max(expectedLength, bytesWritten)),
                    error: ex.Message).ConfigureAwait(false);
            }
            else
            {
                if (ownsPartial) TryDeletePartial(tempPath);
                await _store.SaveCheckpointAsync(null, CancellationToken.None).ConfigureAwait(false);
                await UpdateSnapshotForDestinationAsync(
                    request.DestinationPath,
                    status: OfflineDownloadStatus.Failed,
                    error: ex.Message).ConfigureAwait(false);
            }
            lock (_stateLock) _active = null;
            await DequeueNextAsync().ConfigureAwait(false);
        }
        finally
        {
            _logger.Information("OfflineDownloadCoordinator", $"download end file={Path.GetFileName(request.DestinationPath)}");
        }
    }

    private async Task DequeueNextAsync()
    {
        OfflineDownloadRequest? next;
        lock (_stateLock)
        {
            if (_active is not null) return;
            if (_queue.Count == 0) return;
            next = _queue[0];
            _queue.RemoveAt(0);
            _ = PersistQueueAsync();
        }
        if (next is null) return;
        StartDownload(next, checkpoint: null);
        await Task.CompletedTask;
    }

    private async Task PersistQueueAsync()
    {
        try
        {
            IReadOnlyList<OfflineDownloadRequest> snapshot;
            lock (_stateLock) snapshot = _queue.ToList();
            await _store.SaveQueueAsync(snapshot, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"persist queue failed error={ex.GetType().Name}", ex);
        }
    }

    private async Task UpdateSnapshotForDestinationAsync(
        string destinationPath,
        OfflineDownloadStatus? status = null,
        OfflineDownloadProgress? progress = null,
        OfflineDownloadCheckpoint? checkpoint = null,
        string? error = null,
        string? completedPath = null,
        DateTimeOffset? completedAt = null,
        OfflineContentVerification? contentVerification = null)
    {
        OfflineDownloadSnapshot? nextSnapshot = null;
        OfflineDownloadRow? existingRow = null;
        // Compute the new snapshot under the state lock without touching
        // the ObservableCollection (which must be mutated on the UI thread).
        lock (_stateLock)
        {
            for (var i = 0; i < Rows.Count; i++)
            {
                var r = Rows[i].Snapshot;
                if (!string.Equals(r.Request?.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase)) continue;
                nextSnapshot = r with
                {
                    Status = status ?? r.Status,
                    Progress = progress ?? r.Progress,
                    Checkpoint = checkpoint ?? r.Checkpoint,
                    Error = error ?? r.Error,
                    CompletedPath = completedPath ?? r.CompletedPath,
                    CompletedAt = completedAt ?? r.CompletedAt,
                    ContentVerification = contentVerification ?? r.ContentVerification,
                };
                // S-F review-fix #2: capture the existing row instance so we
                // can mutate its Snapshot in place via UpdateSnapshot. No
                // Rows[i] = ... replacement — that re-targeted the x:Bind
                // container and ProgressBar flickered back to 0.
                existingRow = Rows[i];
                break;
            }
        }
        if (nextSnapshot is null || existingRow is null) return;
        await RunOnDispatcherAsync(() =>
        {
            existingRow.UpdateSnapshot(nextSnapshot);
            SnapshotChanged?.Invoke(this, existingRow);
        }).ConfigureAwait(false);
    }

    private async Task ReplaceRowAsync(string destinationPath, OfflineDownloadRow replacement)
    {
        await RunOnDispatcherAsync(() =>
        {
            for (var i = 0; i < Rows.Count; i++)
            {
                if (string.Equals(Rows[i].Request?.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase))
                {
                    Rows[i] = replacement;
                    SnapshotChanged?.Invoke(this, replacement);
                    return;
                }
            }
            Rows.Add(replacement);
            SnapshotChanged?.Invoke(this, replacement);
        }).ConfigureAwait(false);
    }

    private async Task RunOnDispatcherAsync(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            action();
            return;
        }
        var tcs = new TaskCompletionSource();
        var queued = _dispatcher.TryEnqueue(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (!queued)
        {
            // Fallback: run inline if the dispatcher is gone (process
            // shutdown). Safe because Rows modifications happen only on
            // the dispatcher thread during normal operation.
            action();
            return;
        }
        await tcs.Task.ConfigureAwait(false);
    }

    private async Task<bool> ReadAutoResumeAsync()
    {
        try
        {
            return await _appSettingsStore.GetAsync<bool>(AutoResumeSettingKey, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"auto-resume flag read failed error={ex.GetType().Name}", ex);
            return false;
        }
    }

    private async Task SetAutoResumeAsync(bool pending)
    {
        try
        {
            await _appSettingsStore.SetAsync(AutoResumeSettingKey, pending, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best-effort: a settings write failure must never block pause/exit.
            _logger.Warning("OfflineDownloadCoordinator", $"auto-resume flag write failed error={ex.GetType().Name}", ex);
        }
    }

    private static long PartialLengthOrZero(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static void EnsureLocalFileLength(string path, long expectedLength)
    {
        var actualLength = new FileInfo(path).Length;
        if (actualLength != expectedLength)
            throw new IOException($"The partial file length changed before finalization. Expected {expectedLength} bytes, found {actualLength}.");
    }

    private void TryDeletePartial(string partialPath)
    {
        try { if (File.Exists(partialPath)) File.Delete(partialPath); }
        catch (Exception ex)
        {
            _logger.Warning("OfflineDownloadCoordinator", $"failed to delete partial file={Path.GetFileName(partialPath)} error={ex.GetType().Name}", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _activeCts?.Cancel(); } catch (ObjectDisposedException) { }
        // LIB-2-rf1: symmetric pause CTS lifecycle.
        try { _activePauseCts?.Cancel(); } catch (ObjectDisposedException) { }
        _activePauseCts?.Dispose();
        _shutdownCts.Dispose();
    }
}