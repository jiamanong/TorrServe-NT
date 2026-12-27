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
/// Windows-side JSON-on-disk adapter for <see cref="ILibraryMetadataStore"/>.
/// Mirrors the Swift <c>LibraryMetadataStore</c> (UserDefaults + JSONEncoder)
/// in semantics: per-torrent hash keys normalized via
/// <see cref="string.ToLowerInvariant()"/>, sanity filter on read (entries
/// without both MetadataProvider and MetadataProviderId are dropped, matching
/// Swift <c>allMetadata()</c>), corrupt JSON quarantined to a timestamped
/// sibling rather than silently overwritten, and atomic write via tmp + rename.
///
/// The adapter owns its own JSON DTO so the Core <see cref="LibraryMetadata"/>
/// record stays free of any serialization concerns.
/// </summary>
public sealed class LibraryMetadataStore : ILibraryMetadataStore
{
    private const string TempSuffix = ".tmp";
    private const string CorruptSuffixFormat = ".corrupt-{0}";

    private readonly string _filePath;
    private readonly string _tempPath;
    private readonly IMetadataConfigurationGate _gate;
    // W09.5-r5: serializes the store's writers against each other (long hold
    // during read + serialize). The atomic File.Move is NOT held under this
    // lock — it runs inside IMetadataConfigurationGate._lock so the revision
    // bump is linearized against it.
    private readonly SemaphoreSlim _storeGate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions;

    public LibraryMetadataStore(string filePath, IMetadataConfigurationGate gate)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }
        // W09.5-r5: gate is required so the atomic File.Move can be linearized
        // against the settings-change path's revision bump.
        ArgumentNullException.ThrowIfNull(gate);
        _filePath = filePath;
        _tempPath = filePath + TempSuffix;
        _gate = gate;
        _jsonOptions = new JsonSerializerOptions
        {
            // Emit camelCase for record-like property names (Swift parity:
            // posterURL, sourceURL, tmdbID, metadataProviderID, ...).
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            // No JsonStringEnumConverter: enum fields are typed as string?
            // on the DTO and parsed explicitly in ToCore() to mirror Swift's
            // tolerant decode (unknown metadataProvider -> null, then dropped
            // by the post-decode filter) and Swift's asymmetric mediaKind
            // decode (unknown value -> throws -> file-level quarantine).
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    public async Task<IReadOnlyDictionary<string, LibraryMetadata>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAllTolerantAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    public Task SaveAsync(string torrentHash, LibraryMetadata metadata, CancellationToken cancellationToken = default)
        => SaveCoreAsync(torrentHash, metadata, expectedRevision: null, revisionReader: null, gate: null, cancellationToken);

    public Task SaveAsync(string torrentHash, LibraryMetadata metadata, int expectedRevision, Func<int> revisionReader, IMetadataConfigurationGate gate, CancellationToken cancellationToken = default)
        => SaveCoreAsync(torrentHash, metadata, expectedRevision, revisionReader, gate, cancellationToken);

    private async Task SaveCoreAsync(
        string torrentHash,
        LibraryMetadata metadata,
        int? expectedRevision,
        Func<int>? revisionReader,
        IMetadataConfigurationGate? gate,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(torrentHash))
        {
            throw new ArgumentException("Torrent hash must not be empty.", nameof(torrentHash));
        }
        ArgumentNullException.ThrowIfNull(metadata);
        if (expectedRevision is not null && revisionReader is null)
        {
            throw new ArgumentNullException(nameof(revisionReader));
        }
        if (expectedRevision is not null && gate is null)
        {
            // W09.5-r5: a guarded commit requires both a captured revision and
            // a gate; without the gate there is no shared linearization point.
            throw new ArgumentNullException(nameof(gate));
        }

        var key = NormalizeKey(torrentHash);
        cancellationToken.ThrowIfCancellationRequested();
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // W09.5-r5: pre-read check (fast path). The load-bearing check is
            // INSIDE gate.TryCommitIfCurrent below; this one just avoids disk
            // I/O when we already know the resolution is stale.
            if (cancellationToken.IsCancellationRequested) return;
            if (expectedRevision is { } want && revisionReader!() != want) return;

            var current = await ReadAllStrictAsync(cancellationToken).ConfigureAwait(false);
            var updated = current.SetItem(key, metadata);

            if (cancellationToken.IsCancellationRequested) return;

            // W09.5-r5: write to tmp WITHOUT committing. The atomic move is
            // performed below by gate.TryCommitIfCurrent, which holds the gate's
            // internal lock so the VM cannot bump the revision between the
            // check and the move.
            await WriteToTempAsync(updated, cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested) return;

            // W09.5-r5: linearization point. The atomic File.Move fires inside
            // the gate's lock. If the revision moved during the tmp write, the
            // move is skipped and the file on disk is unchanged. The
            // pre-existing tmp file is orphaned and will be overwritten by
            // the next save (or cleaned up at next process startup).
            if (expectedRevision is { } want2)
            {
                gate!.TryCommitIfCurrent(want2, _tempPath, _filePath);
                // Result intentionally ignored: false => file unchanged (stale
                // payload still on tmp, NOT on the target file); true => file
                // now holds `updated` under `expectedRevision`.
            }
            else
            {
                // Unconditional path (3-arg overload). Perform the move directly.
                // No gate interaction because the caller has no captured revision.
                File.Move(_tempPath, _filePath, overwrite: true);
            }
        }
        finally
        {
            _storeGate.Release();
        }
    }

    public async Task RemoveAsync(
        string torrentHash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(torrentHash))
        {
            return; // mirror Swift no-op for empty hash
        }
        var key = NormalizeKey(torrentHash);
        cancellationToken.ThrowIfCancellationRequested();
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadAllStrictAsync(cancellationToken).ConfigureAwait(false);
            if (!current.ContainsKey(key))
            {
                return;
            }
            var updated = current.Remove(key);
            await WriteToTempAsync(updated, cancellationToken).ConfigureAwait(false);
            // RemoveAsync is unconditional (no captured revision); perform the
            // atomic move directly without going through the gate.
            File.Move(_tempPath, _filePath, overwrite: true);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private static void Log(string message, Exception? ex = null)
    {
        // Diagnostic sink. Swift's LibraryMetadataStore has no logging at
        // all (silently returns [:]). We emit to Debug so a debugger or
        // attached listener can see corruption / I/O errors without
        // pulling in Microsoft.Extensions.Logging (which is not yet a
        // dependency of the Windows csproj). A future composition root
        // can replace this with ILogger forwarding.
        Debug.WriteLine(ex is null
            ? $"[LibraryMetadataStore] {message}"
            : $"[LibraryMetadataStore] {message}: {ex.GetType().Name}: {ex.Message}");
    }

    private static string NormalizeKey(string torrentHash) => torrentHash.ToLowerInvariant();

    private async Task<ImmutableDictionary<string, LibraryMetadata>> ReadAllTolerantAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return ImmutableDictionary<string, LibraryMetadata>.Empty;

        string json;
        try
        {
            json = await File.ReadAllTextAsync(_filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"Library metadata file read failed at {_filePath}; returning empty.", ex);
            return ImmutableDictionary<string, LibraryMetadata>.Empty;
        }

        if (string.IsNullOrWhiteSpace(json))
            return ImmutableDictionary<string, LibraryMetadata>.Empty;

        Dictionary<string, LibraryMetadataDto>? raw;
        try
        {
            raw = JsonSerializer.Deserialize<Dictionary<string, LibraryMetadataDto>>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            QuarantineCorruptFile(ex);
            return ImmutableDictionary<string, LibraryMetadata>.Empty;
        }
        if (raw is null) return ImmutableDictionary<string, LibraryMetadata>.Empty;
        return BuildDictionary(raw);
    }

    private async Task<ImmutableDictionary<string, LibraryMetadata>> ReadAllStrictAsync(
        CancellationToken cancellationToken)
    {
        // Read the file directly without File.Exists precheck:
        // File.Exists returns false for inaccessible files (permission,
        // sharing violation), which would let a mutation treat an existing
        // but unreadable file as missing and overwrite it.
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
            // Genuinely missing - treat as empty so a SaveAsync/RemoveAsync
            // can create a fresh file.
            return ImmutableDictionary<string, LibraryMetadata>.Empty;
        }
        catch (DirectoryNotFoundException)
        {
            return ImmutableDictionary<string, LibraryMetadata>.Empty;
        }
        catch (Exception ex)
        {
            // I/O error (sharing violation, permission denied, disk error).
            // Abort the mutation: do NOT let the caller overwrite an
            // inaccessible file by treating it as missing.
            Log($"Library metadata file read failed at {_filePath}; aborting mutation.", ex);
            throw;
        }

        if (string.IsNullOrWhiteSpace(json))
            return ImmutableDictionary<string, LibraryMetadata>.Empty;

        Dictionary<string, LibraryMetadataDto>? raw;
        try
        {
            raw = JsonSerializer.Deserialize<Dictionary<string, LibraryMetadataDto>>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            QuarantineCorruptFile(ex);
            throw;
        }
        if (raw is null) return ImmutableDictionary<string, LibraryMetadata>.Empty;
        return BuildDictionary(raw);
    }

    private static ImmutableDictionary<string, LibraryMetadata> BuildDictionary(
        Dictionary<string, LibraryMetadataDto> raw)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, LibraryMetadata>();
        foreach (var (rawKey, rawValue) in raw)
        {
            if (rawValue is null) continue;
            LibraryMetadata core;
            try
            {
                core = rawValue.ToCore();
            }
            catch (JsonException)
            {
                // mediaKind unknown string -> file-level quarantine (matches
                // Swift). Rethrow so the outer reader's JsonException catch
                // quarantines the file and returns empty.
                throw;
            }
            // Swift's allMetadata() filter: drop entries that round-tripped
            // with null provider or null provider-ID. The synthesis in
            // ToCore() should have produced both when tmdbID is present,
            // so entries that reach this filter with nulls have no recovery.
            if (core.MetadataProvider is null || core.MetadataProviderId is null)
            {
                continue;
            }
            var normalizedKey = NormalizeKey(rawKey);
            builder.Add(normalizedKey, core);
        }
        return builder.ToImmutable();
    }

    private async Task WriteToTempAsync(
        IReadOnlyDictionary<string, LibraryMetadata> entries,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Build DTO dictionary manually to avoid LINQ on IReadOnlyDictionary.
        var dto = new Dictionary<string, LibraryMetadataDto>(entries.Count);
        foreach (var kv in entries)
        {
            dto[kv.Key] = LibraryMetadataDto.From(kv.Value);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await using (var tmp = new FileStream(
            _tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true))
        {
            await JsonSerializer.SerializeAsync(tmp, dto, _jsonOptions, cancellationToken)
                .ConfigureAwait(false);
            await tmp.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        // NO File.Move here — the move is the commit step, performed under
        // IMetadataConfigurationGate._lock inside SaveCoreAsync. See r5 handoff.
    }

    private void QuarantineCorruptFile(JsonException ex)
    {
        try
        {
            var quarantinePath = _filePath + string.Format(
                CultureInfo.InvariantCulture,
                CorruptSuffixFormat,
                DateTime.UtcNow.Ticks);
            File.Move(_filePath, quarantinePath, overwrite: false);
            Log($"Library metadata file at {_filePath} was corrupt; moved to {quarantinePath}.", ex);
        }
        catch (Exception moveEx)
        {
            Log($"Library metadata file at {_filePath} was corrupt; quarantine move failed: {moveEx.Message}.", ex);
        }
    }

    // Adapter-owned DTO. Field names use [JsonPropertyName] so the wire
    // format matches Swift's JSONEncoder output (which preserves property
    // names verbatim: posterURL, tmdbID, metadataProviderID, ...).
    private sealed class LibraryMetadataDto
    {
        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("posterURL")]
        public string PosterUrl { get; set; } = "";

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = "";

        [JsonPropertyName("source")]
        public string Source { get; set; } = "";

        [JsonPropertyName("sourceURL")]
        public string? SourceUrl { get; set; }

        [JsonPropertyName("tmdbID")]
        public int? TmdbId { get; set; }

        [JsonPropertyName("metadataProvider")]
        public string? MetadataProviderRaw { get; set; }

        [JsonPropertyName("metadataProviderID")]
        public string? MetadataProviderId { get; set; }

        [JsonPropertyName("mediaKind")]
        public string? MediaKindRaw { get; set; }

        [JsonPropertyName("backdropURL")]
        public string BackdropUrl { get; set; } = "";

        [JsonPropertyName("genres")]
        public string[]? Genres { get; set; }

        [JsonPropertyName("runtimeMinutes")]
        public int? RuntimeMinutes { get; set; }

        [JsonPropertyName("releaseDate")]
        public string? ReleaseDate { get; set; }

        [JsonPropertyName("rating")]
        public double? Rating { get; set; }

        [JsonPropertyName("originalTitle")]
        public string OriginalTitle { get; set; } = "";

        [JsonPropertyName("localizedTitle")]
        public string LocalizedTitle { get; set; } = "";

        [JsonPropertyName("season")]
        public int? Season { get; set; }

        [JsonPropertyName("episode")]
        public int? Episode { get; set; }

        [JsonPropertyName("metadataLanguage")]
        public string? MetadataLanguage { get; set; }

        public static LibraryMetadataDto From(LibraryMetadata m)
        {
            string[]? genres = null;
            if (m.Genres is not null)
            {
                // Swift emits [] when no genres; STJ default would emit null.
                // Convert nullable list to non-nullable array to match Swift.
                var src = m.Genres;
                var copy = new string[src.Count];
                for (var i = 0; i < src.Count; i++)
                {
                    copy[i] = src[i];
                }
                genres = copy;
            }
            return new LibraryMetadataDto
            {
                Title = m.Title,
                PosterUrl = m.PosterUrl,
                Summary = m.Summary,
                Source = m.Source,
                SourceUrl = m.SourceUrl,
                TmdbId = m.TmdbId,
                // Write enums via exact-string mapping (ProviderToRaw/KindToRaw)
                // to match Swift raw values byte-for-byte and to coerce invalid
                // in-memory values (e.g. (MetadataProvider)999 from an integer
                // cast outside the defined range) to null on disk. A null here
                // means the field is omitted from JSON (DefaultIgnoreCondition =
                // WhenWritingNull); on read-back the entry will look like a
                // missing-field entry and the tmdbID synthesis logic in ToCore()
                // will run.
                MetadataProviderRaw = ProviderToRaw(m.MetadataProvider),
                MetadataProviderId = m.MetadataProviderId,
                MediaKindRaw = KindToRaw(m.MediaKind),
                BackdropUrl = m.BackdropUrl,
                Genres = genres,
                RuntimeMinutes = m.RuntimeMinutes,
                ReleaseDate = m.ReleaseDate,
                Rating = m.Rating,
                OriginalTitle = m.OriginalTitle,
                LocalizedTitle = m.LocalizedTitle,
                Season = m.Season,
                Episode = m.Episode,
                MetadataLanguage = m.MetadataLanguage,
            };
        }

        public LibraryMetadata ToCore()
        {
            // Swift parity for metadataProvider:
            //   - missing/null + tmdbID != null -> synthesize .tmdb
            //   - missing/null + tmdbID == null -> null
            //   - present + known exact string -> parsed enum
            //   - present + unknown string -> null (no tmdbID fallback;
            //     per LibraryMetadataStore.swift:131-138 the present-but-
            //     unknown case sets metadataProvider = nil without any
            //     synthesis; the entry is then dropped by the post-decode
            //     filter in BuildDictionary).
            MetadataProvider? provider;
            if (MetadataProviderRaw is null)
            {
                provider = TmdbId is not null ? MetadataProvider.Tmdb : null;
            }
            else
            {
                provider = TryParseProvider(MetadataProviderRaw);
            }

            // Swift parity for metadataProviderID: synthesize from tmdbID ONLY
            // when the field is null/missing. Swift's `?? tmdbID.map(String.init)`
            // (LibraryMetadataStore.swift:142) treats Optional("") as non-nil,
            // so empty string is preserved.
            string? providerId = MetadataProviderId;
            if (providerId is null && TmdbId is not null)
            {
                providerId = TmdbId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            // Swift parity for mediaKind: Swift's MediaKind is String-backed,
            // so an explicitly-present empty string is NOT equivalent to a
            // missing field - synthesized init(from:) calls
            // MediaKind(rawValue:"") which is nil and throws
            // DecodingError.dataCorrupted. The whole-file try? wrap at
            // LibraryMetadataStore.swift:186 then discards the entire JSON
            // payload, equivalent to file-level quarantine on Windows. We
            // mirror that by throwing JsonException for null/empty/
            // whitespace/wrong-case/numeric/unknown raw values, letting the
            // outer readers' JsonException catch quarantine the file. The
            // metadataProvider block above behaves differently (it silently
            // maps empty to null with no synthesis) because Swift reads it
            // as String first then calls init(rawValue:), which never throws.
            MediaKind? kind;
            if (MediaKindRaw is null)
            {
                // Swift parity: missing or null field -> null
                // (decodeIfPresent returns nil).
                kind = null;
            }
            else if (TryParseKind(MediaKindRaw) is { } parsedKind)
            {
                // Known exact string -> parsed enum.
                kind = parsedKind;
            }
            else
            {
                // Anything else (including "", whitespace, wrong case,
                // numeric, any unknown non-empty string) -> JsonException
                // for file-level quarantine. Swift parity: synthesized
                // init throws on empty/unknown and the top-level try?
                // wrap turns the whole decode into [:].
                throw new JsonException(
                    $"Unknown mediaKind value '{MediaKindRaw}' in library metadata entry; expected 'movie' or 'tv'.");
            }

            return new LibraryMetadata(
                Title: Title,
                PosterUrl: PosterUrl,
                Summary: Summary,
                Source: Source,
                SourceUrl: SourceUrl,
                TmdbId: TmdbId,
                MetadataProvider: provider,
                MetadataProviderId: providerId,
                MediaKind: kind,
                BackdropUrl: BackdropUrl,
                // Mirror Swift default: empty list when missing, never null.
                Genres: Genres ?? Array.Empty<string>(),
                RuntimeMinutes: RuntimeMinutes,
                ReleaseDate: ReleaseDate,
                Rating: Rating,
                OriginalTitle: OriginalTitle,
                LocalizedTitle: LocalizedTitle,
                Season: Season,
                Episode: Episode,
                MetadataLanguage: MetadataLanguage);
        }

        // ----- Swift wire-format mapping helpers -----
        // These enforce exact-string match against the Swift raw values
        // documented in Sources/Features/Metadata/Models/MetadataModels.swift.
        // Enum.TryParse over-matches because it accepts case-insensitive
        // name matches and numeric underlying-value strings; Swift's
        // String-backed rawValue decoder rejects both. The four/two cases
        // below are exhaustive over the C# Core enums
        // (MetadataProvider: Tmdb, Omdb, Kinopoisk, Anilist; MediaKind:
        // Movie, Tv) per MediaModels.cs:3-4.

        private static MetadataProvider? TryParseProvider(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            return raw switch
            {
                "tmdb" => MetadataProvider.Tmdb,
                "omdb" => MetadataProvider.Omdb,
                "kinopoisk" => MetadataProvider.Kinopoisk,
                "anilist" => MetadataProvider.Anilist,
                _ => null,
            };
        }

        private static MediaKind? TryParseKind(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            return raw switch
            {
                "movie" => MediaKind.Movie,
                "tv" => MediaKind.Tv,
                _ => null,
            };
        }

        private static string? ProviderToRaw(MetadataProvider? provider)
        {
            return provider switch
            {
                MetadataProvider.Tmdb => "tmdb",
                MetadataProvider.Omdb => "omdb",
                MetadataProvider.Kinopoisk => "kinopoisk",
                MetadataProvider.Anilist => "anilist",
                _ => null, // undefined ordinal (e.g. (MetadataProvider)999) -> write null
            };
        }

        private static string? KindToRaw(MediaKind? kind)
        {
            return kind switch
            {
                MediaKind.Movie => "movie",
                MediaKind.Tv => "tv",
                _ => null,
            };
        }
    }
}
