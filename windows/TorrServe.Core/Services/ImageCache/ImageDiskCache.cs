using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Core.Services;

public sealed class ImageCacheOptions
{
    public int MaxEntryBytes { get; init; } = ImageCachePolicy.MaxImageBytes;
    public long MaxTotalBytes { get; init; } = ImageCachePolicy.MaxTotalCacheBytes;
    public int MaxEntries { get; init; } = ImageCachePolicy.MaxEntries;
    public TimeSpan DefaultTtl { get; init; } = ImageCachePolicy.DefaultTtl;
}

/// <summary>
/// App-owned poster/image disk cache under the Clean Break storage root
/// (Library\Cache\Images). Entries are keyed by a SHA-256 digest of the
/// normalized URL and stored as an image plus a separate metadata JSON.
/// Writes are atomic (temp file + move), reads verify length/hash/format,
/// corrupt entries are removed, concurrent requests share one download, and
/// total size / entry count are bounded with LRU eviction.
/// </summary>
public sealed class ImageDiskCache : IImageCache
{
    private static readonly Regex ImageFileRegex = new("^[a-f0-9]{64}\\.(jpg|png|webp|gif)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MetaFileRegex = new("^[a-f0-9]{64}\\.meta\\.json$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TempFileRegex = new("^[a-f0-9]{64}\\.[a-f0-9]{32}\\.tmp$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Regex = new("^[a-f0-9]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _root;
    private readonly IImageDownloader _downloader;
    private readonly TimeProvider _timeProvider;
    private readonly ImageCacheOptions _options;
    private readonly IBackendLogger _logger;
    private readonly ConcurrentDictionary<string, InFlightRequest> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly object _recoveryLock = new();
    private bool _recovered;

    public ImageDiskCache(
        string rootDirectory,
        IImageDownloader downloader,
        TimeProvider? timeProvider = null,
        ImageCacheOptions? options = null,
        IBackendLogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("A cache root is required.", nameof(rootDirectory));
        _root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new ImageCacheOptions();
        _logger = logger ?? NullBackendLogger.Instance;
        if (_options.MaxEntryBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.MaxTotalBytes < _options.MaxEntryBytes) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.MaxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.DefaultTtl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
    }

    public string RootDirectory => _root;

    public async Task<ImageCacheResult> GetImageAsync(string? url, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ImageCachePolicy.TryCreateRequest(url, out var request))
            return new ImageCacheResult(ImageCacheStatus.NotEligible, null, null, null);
        EnsureRecovered();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_inflight.TryGetValue(request.CacheKey, out var existing))
            {
                if (!existing.TryAcquire(out var existingTask)) continue;
                try
                {
                    return await existingTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    existing.Release();
                }
            }

            var created = new InFlightRequest(this, request);
            if (!_inflight.TryAdd(request.CacheKey, created)) continue;
            created.Start();
            try
            {
                return await created.Operation.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                created.Release();
            }
        }
    }

    private void EnsureRecovered()
    {
        if (_recovered) return;
        lock (_recoveryLock)
        {
            if (_recovered) return;
            RecoverFromPreviousRun();
            _recovered = true;
        }
    }

    private void RecoverFromPreviousRun()
    {
        if (!Directory.Exists(_root)) return;
        try
        {
            var expectedImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var metas = new List<string>();
            var images = new List<string>();
            var temps = new List<string>();
            foreach (var path in Directory.EnumerateFiles(_root))
            {
                var name = Path.GetFileName(path);
                if (TempFileRegex.IsMatch(name)) temps.Add(path);
                else if (MetaFileRegex.IsMatch(name)) metas.Add(path);
                else if (ImageFileRegex.IsMatch(name)) images.Add(path);
            }
            // Only our own temp files are removed; foreign files are ignored.
            foreach (var temp in temps) TryDeleteOwnedFile(temp);

            foreach (var metaPath in metas)
            {
                var meta = TryReadMetadata(metaPath);
                if (meta is null || !IsValidMetadataForFile(meta, Path.GetFileName(metaPath)))
                {
                    TryDeleteOwnedFile(metaPath);
                    continue;
                }
                var imagePath = OwnedPath(meta.FileName);
                if (!IsOwnedCacheFilePath(imagePath) || !File.Exists(imagePath))
                {
                    TryDeleteOwnedFile(metaPath);
                    continue;
                }
                expectedImages.Add(meta.FileName);
            }
            foreach (var imagePath in images)
            {
                if (!expectedImages.Contains(Path.GetFileName(imagePath)))
                    TryDeleteOwnedFile(imagePath);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("ImageCache", $"startup recovery failed error={ex.GetType().Name}", ex);
        }
    }

    private async Task<ImageCacheResult> ExecuteCoreAsync(ImageRequest request, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var cached = await ReadCachedEntryAsync(request.CacheKey, cancellationToken).ConfigureAwait(false);
        if (cached is not null && cached.Metadata.ExpiresAtUtc > now)
        {
            await TouchAsync(cached, cancellationToken).ConfigureAwait(false);
            return new ImageCacheResult(ImageCacheStatus.Hit, cached.Bytes, cached.Path, cached.Metadata.ContentType);
        }
        var stale = cached;

        try
        {
            var download = await _downloader.DownloadAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (download.Bytes is null || download.Bytes.Length == 0)
                throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "The downloaded image was empty.");
            if (download.Bytes.Length > _options.MaxEntryBytes)
                throw new ImageDownloadException(ImageDownloadFailure.TooLarge, "The downloaded image exceeded the cache entry limit.");
            if (!ImageCachePolicy.TryClassifyImageBytes(download.Bytes, out var extension, out var contentSniffedType))
                throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "The downloaded image was not a supported raster image.");

            if (download.NoStore)
                return new ImageCacheResult(ImageCacheStatus.Downloaded, download.Bytes, null, contentSniffedType);

            var storedAt = _timeProvider.GetUtcNow();
            var metadata = new ImageCacheMetadata
            {
                Version = 1,
                Key = request.CacheKey,
                FileName = $"{request.CacheKey}.{extension}",
                ContentType = contentSniffedType,
                Bytes = download.Bytes.Length,
                Sha256 = Sha256Hex(download.Bytes),
                StoredAtUtc = storedAt,
                ExpiresAtUtc = download.ExpiresAtUtc,
                LastAccessedAtUtc = storedAt,
                MustRevalidate = download.MustRevalidate,
            };
            var path = await SaveEntryAsync(request.CacheKey, download.Bytes, metadata, cancellationToken).ConfigureAwait(false);
            return new ImageCacheResult(ImageCacheStatus.Downloaded, download.Bytes, path, contentSniffedType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ImageDownloadException ex)
        {
            if (ex.IsPermanentHttpFailure)
            {
                if (stale is not null)
                {
                    await _mutationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try { DeleteEntryFilesSafe(request.CacheKey, stale.Metadata); }
                    finally { _mutationGate.Release(); }
                }
                return new ImageCacheResult(ImageCacheStatus.Unavailable, null, null, null);
            }
            return await UseStaleOrUnavailableAsync(stale, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning("ImageCache", $"download failed keyPrefix={request.CacheKey[..8]} error={ex.GetType().Name}");
            return await UseStaleOrUnavailableAsync(stale, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ImageCacheResult> UseStaleOrUnavailableAsync(CachedImageEntry? stale, CancellationToken cancellationToken)
    {
        if (stale is null || stale.Metadata.MustRevalidate)
            return new ImageCacheResult(ImageCacheStatus.Unavailable, null, null, null);
        await TouchAsync(stale, cancellationToken).ConfigureAwait(false);
        return new ImageCacheResult(ImageCacheStatus.Stale, stale.Bytes, stale.Path, stale.Metadata.ContentType);
    }

    private async Task<CachedImageEntry?> ReadCachedEntryAsync(string key, CancellationToken cancellationToken)
    {
        var metaPath = OwnedPath($"{key}.meta.json");
        if (!File.Exists(metaPath)) return null;
        ImageCacheMetadata? metadata;
        byte[]? bytes;
        try
        {
            var info = new FileInfo(metaPath);
            if (info.Length <= 0 || info.Length > 8 * 1024)
            {
                TryDeleteOwnedFile(metaPath);
                return null;
            }
            metadata = JsonSerializer.Deserialize<ImageCacheMetadata>(await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false), JsonOptions);
            if (metadata is null || !IsValidMetadataForFile(metadata, $"{key}.meta.json"))
            {
                DeleteEntryFilesSafe(key, null);
                return null;
            }
            var imagePath = OwnedPath(metadata.FileName);
            if (!IsOwnedCacheFilePath(imagePath) || !File.Exists(imagePath))
            {
                DeleteEntryFilesSafe(key, metadata);
                return null;
            }
            var imageInfo = new FileInfo(imagePath);
            if (imageInfo.Length <= 0 || imageInfo.Length > _options.MaxEntryBytes || imageInfo.Length != metadata.Bytes)
            {
                DeleteEntryFilesSafe(key, metadata);
                return null;
            }
            bytes = await File.ReadAllBytesAsync(imagePath, cancellationToken).ConfigureAwait(false);
            if (bytes.Length != metadata.Bytes || !string.Equals(Sha256Hex(bytes), metadata.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                DeleteEntryFilesSafe(key, metadata);
                return null;
            }
            if (!ImageCachePolicy.TryClassifyImageBytes(bytes, out var extension, out _)
                || !string.Equals($"{key}.{extension}", metadata.FileName, StringComparison.Ordinal))
            {
                DeleteEntryFilesSafe(key, metadata);
                return null;
            }
            return new CachedImageEntry(metadata, imagePath, bytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.Warning("ImageCache", $"cached entry unreadable keyPrefix={key[..8]} error={ex.GetType().Name}");
            DeleteEntryFilesSafe(key, null);
            return null;
        }
    }

    private async Task TouchAsync(CachedImageEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            var updated = entry.Metadata;
            updated.LastAccessedAtUtc = _timeProvider.GetUtcNow();
            await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var metaPath = OwnedPath($"{updated.Key}.meta.json");
                if (!File.Exists(metaPath)) return;
                var temp = OwnedPath($"{updated.Key}.{Guid.NewGuid():N}.tmp");
                await WriteMetadataTempAsync(temp, updated, cancellationToken).ConfigureAwait(false);
                File.Move(temp, metaPath, overwrite: true);
            }
            finally
            {
                _mutationGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning("ImageCache", $"metadata touch failed keyPrefix={entry.Metadata.Key[..8]} error={ex.GetType().Name}");
        }
    }

    private async Task<string?> SaveEntryAsync(string key, byte[] bytes, ImageCacheMetadata metadata, CancellationToken cancellationToken)
    {
        var finalImage = OwnedPath(metadata.FileName);
        var finalMeta = OwnedPath($"{key}.meta.json");
        var imageTemp = OwnedPath($"{key}.{Guid.NewGuid():N}.tmp");
        var metaTemp = OwnedPath($"{key}.{Guid.NewGuid():N}.tmp");
        var imageMoved = false;
        var metaMoved = false;
        try
        {
            Directory.CreateDirectory(_root);
            await WriteImageTempAsync(imageTemp, bytes, cancellationToken).ConfigureAwait(false);
            if (new FileInfo(imageTemp).Length != bytes.Length)
                throw new IOException("The cached image temp file length did not match.");
            await WriteMetadataTempAsync(metaTemp, metadata, cancellationToken).ConfigureAwait(false);

            await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var previous = TryReadMetadataOnly(key);
                File.Move(imageTemp, finalImage, overwrite: true);
                imageMoved = true;
                File.Move(metaTemp, finalMeta, overwrite: true);
                metaMoved = true;
                if (previous is not null
                    && !string.Equals(previous.FileName, metadata.FileName, StringComparison.Ordinal))
                {
                    var oldPath = OwnedPath(previous.FileName);
                    if (IsOwnedCacheFilePath(oldPath)) TryDeleteOwnedFile(oldPath);
                }
                EvictLocked(key);
            }
            finally
            {
                _mutationGate.Release();
            }
            return finalImage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupTemp(imageTemp);
            CleanupTemp(metaTemp);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CleanupTemp(imageTemp);
            CleanupTemp(metaTemp);
            // Only remove final files replaced by a failed move; an old valid
            // entry is left untouched when temp creation itself failed.
            if (imageMoved) TryDeleteOwnedFile(finalImage);
            if (metaMoved) TryDeleteOwnedFile(finalMeta);
            _logger.Warning("ImageCache", $"store failed keyPrefix={key[..8]} error={ex.GetType().Name}");
            return null;
        }
    }

    private async Task WriteImageTempAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static async Task WriteMetadataTempAsync(string path, ImageCacheMetadata metadata, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(json, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private ImageCacheMetadata? TryReadMetadataOnly(string key)
    {
        try
        {
            var path = OwnedPath($"{key}.meta.json");
            if (!File.Exists(path)) return null;
            var metadata = JsonSerializer.Deserialize<ImageCacheMetadata>(File.ReadAllText(path), JsonOptions);
            return metadata is not null && IsValidMetadataForFile(metadata, $"{key}.meta.json") ? metadata : null;
        }
        catch
        {
            return null;
        }
    }

    private void EvictLocked(string protectedKey)
    {
        try
        {
            if (!Directory.Exists(_root)) return;
            var entries = new List<(ImageCacheMetadata Meta, string MetaPath, string ImagePath, long Size)>();
            var expectedImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var imageFiles = new List<string>();
            foreach (var path in Directory.EnumerateFiles(_root))
            {
                var name = Path.GetFileName(path);
                if (MetaFileRegex.IsMatch(name))
                {
                    var meta = TryReadMetadata(path);
                    if (meta is null || !IsValidMetadataForFile(meta, name))
                    {
                        TryDeleteOwnedFile(path);
                        continue;
                    }
                    var imagePath = OwnedPath(meta.FileName);
                    if (!IsOwnedCacheFilePath(imagePath) || !File.Exists(imagePath))
                    {
                        TryDeleteOwnedFile(path);
                        continue;
                    }
                    var imageLength = new FileInfo(imagePath).Length;
                    var metaLength = new FileInfo(path).Length;
                    entries.Add((meta, path, imagePath, imageLength + metaLength));
                    expectedImages.Add(meta.FileName);
                }
                else if (ImageFileRegex.IsMatch(name))
                {
                    imageFiles.Add(path);
                }
            }
            foreach (var imagePath in imageFiles)
                if (!expectedImages.Contains(Path.GetFileName(imagePath)))
                    TryDeleteOwnedFile(imagePath);

            var total = entries.Sum(e => e.Size);
            var ordered = entries.OrderBy(e => e.Meta.LastAccessedAtUtc).ThenBy(e => e.Meta.StoredAtUtc).ThenBy(e => e.Meta.Key, StringComparer.Ordinal).ToList();
            foreach (var entry in ordered)
            {
                if (total <= _options.MaxTotalBytes && entries.Count <= _options.MaxEntries) break;
                if (string.Equals(entry.Meta.Key, protectedKey, StringComparison.Ordinal))
                    continue;
                TryDeleteOwnedFile(entry.MetaPath);
                TryDeleteOwnedFile(entry.ImagePath);
                total -= entry.Size;
                entries.Remove(entry);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("ImageCache", $"eviction failed error={ex.GetType().Name}");
        }
    }

    private static ImageCacheMetadata? TryReadMetadata(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > 8 * 1024) return null;
            return JsonSerializer.Deserialize<ImageCacheMetadata>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidMetadataForFile(ImageCacheMetadata metadata, string expectedMetaFileName)
    {
        if (metadata.Version != 1) return false;
        if (!Sha256Regex.IsMatch(metadata.Key)) return false;
        if (!string.Equals(expectedMetaFileName, $"{metadata.Key}.meta.json", StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(metadata.FileName) || !ImageFileRegex.IsMatch(metadata.FileName)) return false;
        if (!metadata.FileName.StartsWith(metadata.Key + ".", StringComparison.Ordinal)) return false;
        if (metadata.Bytes <= 0) return false;
        if (!Sha256Regex.IsMatch(metadata.Sha256)) return false;
        if (metadata.StoredAtUtc == default || metadata.ExpiresAtUtc == default || metadata.LastAccessedAtUtc == default) return false;
        if (!string.Equals(metadata.ContentType, "image/jpeg", StringComparison.Ordinal)
            && !string.Equals(metadata.ContentType, "image/png", StringComparison.Ordinal)
            && !string.Equals(metadata.ContentType, "image/gif", StringComparison.Ordinal)
            && !string.Equals(metadata.ContentType, "image/webp", StringComparison.Ordinal))
            return false;
        return true;
    }

    private void DeleteEntryFilesSafe(string key, ImageCacheMetadata? metadata)
    {
        var metaPath = OwnedPath($"{key}.meta.json");
        TryDeleteOwnedFile(metaPath);
        if (metadata is not null && IsValidImageFileNameForMetadata(metadata))
        {
            var imagePath = OwnedPath(metadata.FileName);
            if (IsOwnedCacheFilePath(imagePath)) TryDeleteOwnedFile(imagePath);
            return;
        }
        foreach (var extension in new[] { "jpg", "png", "gif", "webp" })
        {
            var imagePath = OwnedPath($"{key}.{extension}");
            if (IsOwnedCacheFilePath(imagePath)) TryDeleteOwnedFile(imagePath);
        }
    }

    private static bool IsValidImageFileNameForMetadata(ImageCacheMetadata metadata)
    {
        if (string.IsNullOrEmpty(metadata.FileName) || !ImageFileRegex.IsMatch(metadata.FileName)) return false;
        if (metadata.FileName.Contains('/') || metadata.FileName.Contains('\\') || metadata.FileName.Contains("..")) return false;
        return metadata.FileName.StartsWith(metadata.Key + ".", StringComparison.Ordinal);
    }

    private string OwnedPath(string fileName) => Path.Combine(_root, fileName);

    private bool IsOwnedCacheFilePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var prefix = _root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var name = Path.GetFileName(full);
            if (!string.Equals(full, Path.Combine(_root, name), StringComparison.OrdinalIgnoreCase)) return false;
            return ImageFileRegex.IsMatch(name) || MetaFileRegex.IsMatch(name) || TempFileRegex.IsMatch(name);
        }
        catch
        {
            return false;
        }
    }

    private void TryDeleteOwnedFile(string path)
    {
        try
        {
            if (!IsOwnedCacheFilePath(path)) return;
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup; a locked file is retried on the next scan.
        }
    }

    private void CleanupTemp(string path) => TryDeleteOwnedFile(path);

    private static string Sha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private void RemoveInFlight(string key, InFlightRequest request)
        => _inflight.TryRemove(new KeyValuePair<string, InFlightRequest>(key, request));

    private sealed class InFlightRequest
    {
        private readonly ImageDiskCache _owner;
        private readonly ImageRequest _request;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _gate = new();
        private readonly TaskCompletionSource<ImageCacheResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiters = 1;
        private bool _abandoned;

        public InFlightRequest(ImageDiskCache owner, ImageRequest request)
        {
            _owner = owner;
            _request = request;
        }

        public Task<ImageCacheResult> Operation => _completion.Task;

        public void Start() => _ = ExecuteAsync();

        public bool TryAcquire(out Task<ImageCacheResult> operation)
        {
            lock (_gate)
            {
                if (_abandoned)
                {
                    operation = null!;
                    return false;
                }
                _waiters++;
                operation = Operation;
                return true;
            }
        }

        public void Release()
        {
            var cancel = false;
            lock (_gate)
            {
                _waiters--;
                if (_waiters <= 0 && !Operation.IsCompleted)
                {
                    _abandoned = true;
                    cancel = true;
                }
            }
            if (cancel)
            {
                try { _cts.Cancel(); } catch { }
            }
        }

        private async Task ExecuteAsync()
        {
            try
            {
                var result = await _owner.ExecuteCoreAsync(_request, _cts.Token).ConfigureAwait(false);
                _completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                _completion.TrySetCanceled();
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
            finally
            {
                _owner.RemoveInFlight(_request.CacheKey, this);
                _cts.Dispose();
            }
        }
    }

    private sealed record CachedImageEntry(ImageCacheMetadata Metadata, string Path, byte[] Bytes);

    private sealed class ImageCacheMetadata
    {
        public int Version { get; set; }
        public string Key { get; set; } = "";
        public string FileName { get; set; } = "";
        public string ContentType { get; set; } = "";
        public long Bytes { get; set; }
        public string Sha256 { get; set; } = "";
        public DateTimeOffset StoredAtUtc { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public DateTimeOffset LastAccessedAtUtc { get; set; }
        public bool MustRevalidate { get; set; }
    }
}
