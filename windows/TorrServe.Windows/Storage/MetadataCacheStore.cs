using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Storage;

/// <summary>
/// Windows-side JSON-on-disk adapter for <see cref="IMetadataCache"/>.
/// Mirrors the Swift <c>MetadataCache</c> actor (file-backed JSON cache) in
/// semantics:
/// <list type="bullet">
///   <item>Per-key TTL — found entries live 30 days; cached not-found entries
///     live 1 day; expired entries are treated as misses and lazily evicted
///     on next read.</item>
///   <item>Missing vs cached-null distinguished via the
///     <see cref="MetadataCacheEntry"/> wrapper: an outer-null from
///     <see cref="GetAsync"/> means the key is absent (or expired and
///     evicted); a present entry with a null <c>Value</c> means the resolver
///     previously cached a not-found.</item>
///   <item>Unavailability is not cached — the resolver itself only writes
///     success or not-found outcomes; transient network failures fall
///     through to <c>MetadataResolutionStatus.Unavailable</c> every call.</item>
///   <item>Corrupt JSON is permissive: the on-disk file is reset to an empty
///     cache (matches Swift's <c>try?</c> decode in
///     <c>MetadataCache.loadIfNeeded()</c>). No quarantine is performed —
///     this is an intentional divergence from <see cref="LibraryMetadataStore"/>'s
///     quarantine-on-corrupt policy because the Swift reference itself does
///     not quarantine.</item>
/// </list>
/// Thread-safety: a <see cref="SemaphoreSlim"/>(1, 1) serialises all
/// read-modify-write sequences so concurrent callers cannot interleave a
/// half-written tmp file with a fresh <see cref="File.Move"/>. Cross-process
/// safety is not guaranteed (no <c>Mutex</c>); the adapter is intended for
/// in-process use.
/// </summary>
public sealed class MetadataCacheStore : IMetadataCache
{
    private const string TempSuffix = ".tmp";

    // Swift parity: MetadataCache.swift lines 19-20.
    private static readonly TimeSpan SuccessTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan NotFoundTtl = TimeSpan.FromDays(1);

    private readonly string _filePath;
    private readonly string _tempPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions;

    public MetadataCacheStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }
        _filePath = filePath;
        _tempPath = filePath + TempSuffix;
        _jsonOptions = new JsonSerializerOptions
        {
            // camelCase matches the Swift MetadataCache Record property names
            // (cachedAt, value) verbatim.
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        // F-01: no orphan .tmp cleanup in the constructor. WriteAllInternalAsync
        // opens the temp file with FileMode.Create (a leftover from a crashed
        // write is overwritten), and construction must not mutate shared state
        // before the single-instance gate has confirmed this process is primary.
    }

    public async Task<MetadataCacheEntry?> GetAsync(
        string cacheKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(cacheKey))
        {
            return null;
        }
        var normalizedKey = cacheKey.ToLowerInvariant();
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await ReadAllPermissiveAsync(cancellationToken).ConfigureAwait(false);
            if (!records.TryGetValue(normalizedKey, out var record))
            {
                return null;
            }
            if (IsExpired(record, DateTime.UtcNow))
            {
                // Mirror Swift's lazy eviction: drop the expired entry, persist,
                // and report a miss. Avoids accumulating stale entries across
                // app restarts.
                var pruned = records.Remove(normalizedKey);
                await WriteAllInternalAsync(pruned, cancellationToken).ConfigureAwait(false);
                return null;
            }
            return new MetadataCacheEntry(record.Value);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetAsync(
        string cacheKey,
        MediaMetadata? value,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(cacheKey))
        {
            return;
        }
        var normalizedKey = cacheKey.ToLowerInvariant();
        var record = new CacheRecord(value, DateTime.UtcNow);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await ReadAllPermissiveAsync(cancellationToken).ConfigureAwait(false);
            var updated = records.SetItem(normalizedKey, record);
            await WriteAllInternalAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(
        string cacheKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(cacheKey))
        {
            return;
        }
        var normalizedKey = cacheKey.ToLowerInvariant();
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await ReadAllPermissiveAsync(cancellationToken).ConfigureAwait(false);
            if (!records.ContainsKey(normalizedKey))
            {
                return;
            }
            var updated = records.Remove(normalizedKey);
            await WriteAllInternalAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Swift has no bulk-clear. The Windows contract exposes one for
            // future settings-screen use; behaviour is the same as truncating
            // the file to an empty cache.
            await WriteAllInternalAsync(
                ImmutableDictionary<string, CacheRecord>.Empty,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsExpired(CacheRecord record, DateTime nowUtc)
    {
        var ttl = record.Value is null ? NotFoundTtl : SuccessTtl;
        // Matches Swift MetadataCache.swift:33-37: `now - cachedAt < lifetime`.
        // Since lifetime is always positive, this inequality holds for BOTH
        // positive elapsed (entry within TTL) AND negative elapsed (clock
        // skew producing a future-stamped entry). A future-stamped entry is
        // therefore treated as NOT expired, mirroring Swift exactly. Do not
        // change this without a parity defect.
        var elapsed = nowUtc - record.StoredAtUtc;
        return elapsed >= ttl;
    }

    private static void Log(string message, Exception? ex = null)
    {
        // Same convention as LibraryMetadataStore: emit to Debug so a
        // debugger or attached listener sees I/O errors without pulling in
        // Microsoft.Extensions.Logging (not yet a Windows csproj dependency).
        // A future composition root can replace this with ILogger forwarding.
        Debug.WriteLine(ex is null
            ? $"[MetadataCacheStore] {message}"
            : $"[MetadataCacheStore] {message}: {ex.GetType().Name}: {ex.Message}");
    }

    private async Task<ImmutableDictionary<string, CacheRecord>> ReadAllPermissiveAsync(
        CancellationToken cancellationToken)
    {
        // Matches Swift MetadataCache.loadIfNeeded(): try? the read and the
        // decode, and on any failure start with an empty cache. I/O errors
        // and JSON errors both fall through to the empty-cache path. No
        // quarantine (Swift does not quarantine either).
        string json;
        try
        {
            json = await File.ReadAllTextAsync(_filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return ImmutableDictionary<string, CacheRecord>.Empty;
        }
        catch (DirectoryNotFoundException)
        {
            return ImmutableDictionary<string, CacheRecord>.Empty;
        }
        catch (Exception ex)
        {
            Log($"Metadata cache read failed at {_filePath}; starting with empty cache.", ex);
            return ImmutableDictionary<string, CacheRecord>.Empty;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return ImmutableDictionary<string, CacheRecord>.Empty;
        }

        Dictionary<string, CacheRecordDto>? raw;
        try
        {
            raw = JsonSerializer.Deserialize<Dictionary<string, CacheRecordDto>>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            Log($"Metadata cache JSON at {_filePath} is corrupt; starting with empty cache.", ex);
            return ImmutableDictionary<string, CacheRecord>.Empty;
        }
        if (raw is null)
        {
            return ImmutableDictionary<string, CacheRecord>.Empty;
        }

        var builder = ImmutableDictionary.CreateBuilder<string, CacheRecord>();
        foreach (var (rawKey, rawValue) in raw)
        {
            if (rawValue is null)
            {
                continue;
            }
            CacheRecord record;
            try
            {
                record = rawValue.ToCore();
            }
            catch (Exception ex)
            {
                // Per-entry tolerance: drop a single bad entry without
                // dropping the whole file. Swift itself resets on any decode
                // error; we are stricter on per-entry protection because
                // the audit (E2) called for "drop invalid, keep valid".
                Log($"Skipping invalid metadata cache entry '{rawKey}'.", ex);
                continue;
            }
            builder.Add(rawKey.ToLowerInvariant(), record);
        }
        return builder.ToImmutable();
    }

    private async Task WriteAllInternalAsync(
        ImmutableDictionary<string, CacheRecord> records,
        CancellationToken cancellationToken)
    {
        // Swift parity: MetadataCache.persist() uses
        // `Data.write(to:, options: .atomic)`. On Windows the equivalent is
        // write-to-tmp + File.Move(overwrite: true), which uses MoveFileEx
        // (MOVEFILE_REPLACE_EXISTING) and is atomic on NTFS within one
        // volume. Both paths must live on the same volume (the default
        // LocalApplicationData path guarantees this).
        var dto = new Dictionary<string, CacheRecordDto>(records.Count, StringComparer.Ordinal);
        foreach (var (key, record) in records)
        {
            dto[key] = CacheRecordDto.From(record);
        }

        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            await using (var tmp = new FileStream(
                _tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(tmp, dto, _jsonOptions, cancellationToken).ConfigureAwait(false);
                await tmp.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(_tempPath, _filePath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            // Best-effort cleanup of the orphan tmp on cancellation; do not
            // throw a second exception from the cleanup path.
            TryDeleteTemp();
            throw;
        }
        catch (Exception ex)
        {
            Log($"Metadata cache write failed at {_filePath}.", ex);
            TryDeleteTemp();
            // Do not propagate. A failed write degrades to a miss on the
            // next read, matching Swift's swallow-and-continue in persist().
        }
    }

    private void TryDeleteTemp()
    {
        try
        {
            if (File.Exists(_tempPath))
            {
                File.Delete(_tempPath);
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to remove orphan temp file at {_tempPath}.", ex);
        }
    }

    /// <summary>
    /// Internal record stored per cache key. Mirrors Swift's private
    /// <c>MetadataCache.Record</c> struct (metadata + cachedAt).
    /// </summary>
    private sealed record CacheRecord(MediaMetadata? Value, DateTime StoredAtUtc);

    /// <summary>
    /// Adapter-owned DTO so the Core <see cref="MediaMetadata"/> record stays
    /// free of STJ attributes. Same pattern as LibraryMetadataStore's
    /// LibraryMetadataDto. Wire property names match Swift's
    /// MediaMetadata verbatim (posterURL, backdropURL, etc.).
    /// </summary>
    private sealed class CacheRecordDto
    {
        [JsonPropertyName("value")]
        public MediaMetadataDto? Value { get; set; }

        [JsonPropertyName("cachedAt")]
        public DateTime CachedAtUtc { get; set; }

        public static CacheRecordDto From(CacheRecord record) => new()
        {
            Value = record.Value is null ? null : MediaMetadataDto.From(record.Value),
            CachedAtUtc = DateTime.SpecifyKind(record.StoredAtUtc, DateTimeKind.Utc),
        };

        public CacheRecord ToCore() => new(
            Value is null ? null : Value.ToCore(),
            DateTime.SpecifyKind(CachedAtUtc, DateTimeKind.Utc));
    }

    /// <summary>
    /// Adapter-owned MediaMetadata DTO. Wire names match Swift's
    /// MediaMetadata verbatim; <see cref="Uri"/> round-trips as
    /// <see cref="Uri.AbsoluteUri"/> string.
    /// </summary>
    private sealed class MediaMetadataDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("provider")]
        public string Provider { get; set; } = "";

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = "";

        [JsonPropertyName("localizedTitle")]
        public string LocalizedTitle { get; set; } = "";

        [JsonPropertyName("originalTitle")]
        public string OriginalTitle { get; set; } = "";

        [JsonPropertyName("overview")]
        public string Overview { get; set; } = "";

        [JsonPropertyName("genres")]
        public List<string> Genres { get; set; } = new();

        [JsonPropertyName("runtimeMinutes")]
        public int? RuntimeMinutes { get; set; }

        [JsonPropertyName("releaseDate")]
        public string? ReleaseDate { get; set; }

        [JsonPropertyName("rating")]
        public double Rating { get; set; }

        [JsonPropertyName("posterURL")]
        public string? PosterUrl { get; set; }

        [JsonPropertyName("backdropURL")]
        public string? BackdropUrl { get; set; }

        public static MediaMetadataDto From(MediaMetadata m) => new()
        {
            Id = m.Id,
            Provider = ProviderToRaw(m.Provider),
            Kind = KindToRaw(m.Kind),
            LocalizedTitle = m.LocalizedTitle,
            OriginalTitle = m.OriginalTitle,
            Overview = m.Overview,
            Genres = new List<string>(m.Genres),
            RuntimeMinutes = m.RuntimeMinutes,
            ReleaseDate = m.ReleaseDate,
            Rating = m.Rating,
            PosterUrl = m.PosterUrl?.AbsoluteUri,
            BackdropUrl = m.BackdropUrl?.AbsoluteUri,
        };

        public MediaMetadata ToCore() => new(
            Id: Id,
            Provider: ParseProvider(Provider),
            Kind: ParseKind(Kind),
            LocalizedTitle: LocalizedTitle,
            OriginalTitle: OriginalTitle,
            Overview: Overview,
            Genres: Genres,
            RuntimeMinutes: RuntimeMinutes,
            ReleaseDate: ReleaseDate,
            Rating: Rating,
            PosterUrl: ParseUri(PosterUrl),
            BackdropUrl: ParseUri(BackdropUrl));

        private static string ProviderToRaw(MetadataProvider provider) => provider switch
        {
            MetadataProvider.Tmdb => "tmdb",
            MetadataProvider.Omdb => "omdb",
            MetadataProvider.Kinopoisk => "kinopoisk",
            MetadataProvider.Anilist => "anilist",
            _ => "",
        };

        private static MetadataProvider ParseProvider(string raw) => raw switch
        {
            "tmdb" => MetadataProvider.Tmdb,
            "omdb" => MetadataProvider.Omdb,
            "kinopoisk" => MetadataProvider.Kinopoisk,
            "anilist" => MetadataProvider.Anilist,
            // Unknown provider: throw so the outer per-entry catch drops
            // this record. Mirrors ParseKind's strict policy. Swift itself
            // rejects the entire cache file on any unknown provider (Swift
            // JSONDecoder against a String-backed enum throws dataCorrupted);
            // we are stricter by keeping the rest of the cache intact.
            // Coercing to Tmdb would silently misattribute downstream (wrong
            // MetadataProviderUrls.Source link, wrong metadataProvider label).
            _ => throw new JsonException($"Unknown metadataProvider value '{raw}' in metadata cache entry."),
        };

        private static string KindToRaw(MediaKind kind) => kind switch
        {
            MediaKind.Movie => "movie",
            MediaKind.Tv => "tv",
            _ => "",
        };

        private static MediaKind ParseKind(string raw) => raw switch
        {
            "movie" => MediaKind.Movie,
            "tv" => MediaKind.Tv,
            // Unknown kind: throw so the outer per-entry catch drops this
            // record. This is intentionally stricter than the unknown
            // provider fallback because the Swift MediaKind raw values are
            // a closed set and any other string indicates corruption.
            _ => throw new JsonException($"Unknown mediaKind value '{raw}' in metadata cache entry."),
        };

        private static Uri? ParseUri(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;
        }
    }
}
