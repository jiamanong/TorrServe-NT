using TorrServe.Core.Models;
using TorrServe.Core.Services;

namespace TorrServe.Core.Abstractions;

public interface ITorrServerClient
{
    Task<IReadOnlyList<NativeTorrent>> ListTorrentsAsync(CancellationToken cancellationToken = default);
    Task<NativeTorrent> GetTorrentAsync(string hash, CancellationToken cancellationToken = default);
    Task<NativeTorrent> AddMagnetAsync(string magnet, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default);
    Task RemoveTorrentAsync(string hash, CancellationToken cancellationToken = default);
    Task DropTorrentCacheAsync(string hash, CancellationToken cancellationToken = default);
    Task<TorrServerCacheState> GetCacheStateAsync(string hash, CancellationToken cancellationToken = default);
    Task<TorrServerSettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task UpdateSettingsAsync(TorrServerSettingsSnapshot current, TorrServerSettingsDraft draft, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NativeTorrent>> UploadTorrentAsync(Stream torrent, string fileName, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default);
    Task UpdateMetadataAsync(string hash, string title, string poster, string category, CancellationToken cancellationToken = default);
    Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file);

    /// <summary>
    /// W06.2: open an HTTP response stream for the torrent file via
    /// TorrServer's <c>/stream/</c> endpoint. Caller MUST dispose the
    /// returned <see cref="Stream"/>. CancellationToken is forwarded
    /// to the underlying <see cref="System.Net.Http.HttpClient"/>. Throws
    /// <see cref="System.Net.Http.HttpRequestException"/> on non-2xx.
    /// No BasicAuth (matches TorrServerProcessManager.cs:73-77).
    /// </summary>
    Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default);
    Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default);
    Task CheckHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// PM-063: MatriX <c>/viewed</c> list for one torrent. Returns an empty
    /// list when the server has no viewed state for the hash.
    /// </summary>
    Task<IReadOnlyList<TorrentViewedFile>> GetViewedFilesAsync(string torrentHash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sidebar-speed source, mirroring macOS
    /// <c>Sources/Core/TorrServer/TorrServerSpeedMonitor.swift</c>: GET
    /// <c>/stat</c> and return the cumulative <c>BytesReadData</c> counter
    /// (fallback <c>BytesReadUsefulData</c>, then <c>BytesRead</c>) in
    /// bytes, or <c>null</c> when the counter cannot be read. Callers
    /// derive the speed from the delta between two samples; a single
    /// snapshot carries no speed.
    /// </summary>
    Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default);
}

public interface IMetadataProviderClient
{
    MetadataProvider Provider { get; }
    Task<IReadOnlyList<MediaSearchResult>> SearchAsync(ParsedMediaName query, string language, CancellationToken cancellationToken = default);
    Task<MediaMetadata?> GetDetailsAsync(string id, MediaKind kind, string language, CancellationToken cancellationToken = default);
}

public sealed record MetadataProviderConfiguration(Uri ApiBaseUri, string ApiKey);

public interface IMetadataConfigurationProvider
{
    // W09.4: switched from sync to async to stop blocking the UI thread on
    // DPAPI unprotect. The implementation reads via ICredentialStore, which
    // is already async; the previous sync shape forced a GetAwaiter().GetResult()
    // bridge on the caller's thread. CancellationToken must be honored on
    // entry and forwarded to every inner await; DPAPI itself is synchronous
    // and cannot be interrupted, but a fast pre-check still surfaces an
    // already-cancelled operation without paying the unprotect cost.
    ValueTask<MetadataProviderConfiguration?> GetConfigurationAsync(
        MetadataProvider provider,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Beta 2: built-in API keys embedded in the Windows binary in an
/// obfuscated representation. The <see cref="IMetadataConfigurationProvider"/>
/// precedence is personal (DPAPI-encrypted) key > this built-in value > null.
/// <see cref="MetadataProvider.Anilist"/> has no key and is never queried
/// through this interface.
/// </summary>
public interface IBuiltInMetadataKeys
{
    /// <summary>
    /// Returns the built-in API key for <paramref name="provider"/> or
    /// null if no built-in key is configured for it. Returns null for
    /// <see cref="MetadataProvider.Anilist"/> and
    /// <see cref="MetadataProvider.None"/>.
    /// </summary>
    string? GetApiKey(MetadataProvider provider);

    /// <summary>
    /// Reports whether a built-in key exists for <paramref name="provider"/>
    /// without decoding its value. Returns false for
    /// <see cref="MetadataProvider.Anilist"/> and
    /// <see cref="MetadataProvider.None"/>.
    /// </summary>
    bool HasApiKey(MetadataProvider provider);
}

public interface IMetadataApiKeyValidator
{
    Task<MetadataApiKeyValidationResult> ValidateAsync(MetadataProvider provider, string apiKey, CancellationToken cancellationToken = default);
}

public interface ITorrentSearchClient
{
    Task<IReadOnlyList<TorrentSearchResult>> SearchAsync(string query, TorrentSearchProvider provider, CancellationToken cancellationToken = default);
}

public interface IJackettClient
{
    Task<IReadOnlyList<TorrentSearchResult>> SearchAsync(JackettConfiguration configuration, string query, CancellationToken cancellationToken = default);

    // W12: t=caps probe used by Settings -> Interface & Search before saving.
    Task CheckAsync(JackettConfiguration configuration, CancellationToken cancellationToken = default);

    // SP-11: resolves an HTTP-only result's enclosure into either a magnet
    // string or the .torrent payload so the add flow can upload it. The
    // configured server is required so every download URL and redirect is
    // validated against the Jackett origin before it is requested.
    Task<JackettDownloadPayload> DownloadAsync(JackettConfiguration configuration, TorrentSearchResult result, CancellationToken cancellationToken = default);
}

/// <summary>
/// W09.5-r5: synchronization primitive shared between the settings-change
/// path (which bumps the configuration revision) and the metadata store
/// (which performs the atomic file commit). Both <see cref="BumpRevision"/>
/// and <see cref="TryCommitIfCurrent"/> are synchronous and acquire the
/// same internal lock, so the VM cannot bump the revision between the
/// store's check and its atomic File.Move.
/// </summary>
public interface IMetadataConfigurationGate
{
    /// <summary>Current monotonic configuration revision. Volatile read.</summary>
    int CurrentRevision { get; }

    /// <summary>
    /// Synchronously bump the configuration revision under the gate's
    /// internal lock. Returns the NEW value. Must NOT be awaited
    /// internally and must NOT be called from within an async context;
    /// it is a synchronous critical section only.
    /// </summary>
    int BumpRevision();

    /// <summary>
    /// Synchronously attempt the atomic file commit. Inside the gate's
    /// lock, re-checks the revision; if it still equals
    /// <paramref name="expectedRevision"/>, calls
    /// <c>File.Move(tempPath, finalPath, overwrite: true)</c> and returns
    /// true. Otherwise returns false without touching the file. No
    /// awaits inside the body.
    /// </summary>
    bool TryCommitIfCurrent(int expectedRevision, string tempPath, string finalPath);
}

public interface ILibraryMetadataStore
{
    Task<IReadOnlyDictionary<string, LibraryMetadata>> LoadAllAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Saves a metadata entry under the given torrent hash.
    /// Unconditional commit: callers without a captured revision use this.
    /// </summary>
    Task SaveAsync(string torrentHash, LibraryMetadata metadata, CancellationToken cancellationToken = default);

    /// <summary>
    /// W09.5-r3: guarded commit. The store invokes <paramref name="revisionReader"/>
    /// inside its internal gate-held critical section and aborts (without touching
    /// disk) if the reader returns a value different from <paramref name="expectedRevision"/>.
    /// Use this overload from any path that captured a configuration revision at the
    /// start of resolution, so a settings change during the I/O cannot commit a stale
    /// payload. <paramref name="revisionReader"/> must be a side-effect-free accessor
    /// (typically <c>() =&gt; Volatile.Read(ref _field)</c>) and is invoked at most once.
    /// The <paramref name="gate"/> argument shares its internal lock with the
    /// settings-change path so the store's atomic File.Move is linearized against
    /// the revision bump; the gate is required when <paramref name="expectedRevision"/>
    /// is supplied.
    /// </summary>
    Task SaveAsync(string torrentHash, LibraryMetadata metadata, int expectedRevision, Func<int> revisionReader, IMetadataConfigurationGate gate, CancellationToken cancellationToken = default);
    Task RemoveAsync(string torrentHash, CancellationToken cancellationToken = default);
}

public interface IMetadataCache
{
    Task<MetadataCacheEntry?> GetAsync(string cacheKey, CancellationToken cancellationToken = default);
    Task SetAsync(string cacheKey, MediaMetadata? value, CancellationToken cancellationToken = default);
    Task RemoveAsync(string cacheKey, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public sealed record MetadataCacheEntry(MediaMetadata? Value);

public interface IOfflineDownloadStore
{
    Task<IReadOnlyList<OfflineDownloadRequest>> LoadQueueAsync(CancellationToken cancellationToken = default);
    Task SaveQueueAsync(IReadOnlyList<OfflineDownloadRequest> queue, CancellationToken cancellationToken = default);
    Task<OfflineDownloadCheckpoint?> LoadCheckpointAsync(CancellationToken cancellationToken = default);
    Task SaveCheckpointAsync(OfflineDownloadCheckpoint? checkpoint, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OfflineDownloadRecord>> LoadHistoryAsync(CancellationToken cancellationToken = default);
    Task AppendHistoryAsync(OfflineDownloadRecord record, CancellationToken cancellationToken = default);
    // S-F: symmetric writer. Mirrors SaveQueueAsync — caller supplies the
    // full filtered list, store writes atomically. Used by the Remove path
    // to drop a history entry when the local file moves to the Recycle Bin.
    Task SaveHistoryAsync(IReadOnlyList<OfflineDownloadRecord> records, CancellationToken cancellationToken = default);
}

public interface IOfflineDownloader
{
    /// <summary>Enqueue a new download. Returns the current snapshot (may be Queued if another is active).</summary>
    Task<OfflineDownloadSnapshot> EnqueueAsync(OfflineDownloadRequest request, CancellationToken cancellationToken = default);

    /// <summary>Cancel an in-flight or queued download. No-op if not found.</summary>
    Task CancelAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>Retry a failed/cancelled download. No-op if currently active.</summary>
    Task RetryAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>Remove a completed download (file + history). No-op if active.</summary>
    Task RemoveAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>LIB-2-rf1: pause an active download — preserves the .torrserve-part and checkpoint; surfaces .Paused. No-op if not active.</summary>
    Task PauseAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>LIB-2-rf1: resume a paused download via HTTP Range + If-Range. No-op if no .Paused row matches.</summary>
    Task ResumeAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// W06.2 review-fix #2: return the live coordinator snapshots so the
    /// Library page can show a per-file status badge that only renders when
    /// the request was actually accepted. Synchronous read of the in-memory
    /// collection — no I/O. Snapshots are immutable records.
    /// </summary>
    IReadOnlyList<OfflineDownloadSnapshot> GetCurrentSnapshots();

    /// <summary>
    /// S-F.1 rf12.2: fires whenever the coordinator's Rows collection
    /// changes (add / remove / replace). LibraryVM subscribes so the
    /// per-file offline-status cache stays in sync with history rows
    /// that InitializeAsync lands asynchronously after the Library has
    /// already rendered (cold-start race between the asynchronous history
    /// load and the Library render).
    /// </summary>
    event EventHandler? RowsChanged;
}

public interface IAppSettingsStore
{
    ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default);
    ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);
}

public interface ICredentialStore
{
    ValueTask<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default);
    ValueTask SetSecretAsync(string key, string secret, CancellationToken cancellationToken = default);
    ValueTask RemoveSecretAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>
/// W07.4: parses raw activation input (cold-launch command-line arguments
/// from <c>Environment.GetCommandLineArgs()</c>, or the structured payload
/// delivered by <c>AppInstance.RedirectActivationToAsync</c> on reactivation
/// after a single-instance redirect) into validated
/// <see cref="Models.AppActivationRequest"/> items. Implementations are
/// expected to reject malformed magnet URIs and suspicious .torrent paths
/// before returning; the rest of the app does not re-validate the shape.
/// </summary>
public interface IAppActivationParser
{
    IReadOnlyList<Models.AppActivationRequest> Parse(IEnumerable<string> commandLineArgs);
}
