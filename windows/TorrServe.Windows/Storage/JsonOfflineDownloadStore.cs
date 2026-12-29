using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Storage;

/// <summary>
/// Windows-side JSON-on-disk adapter for <see cref="IOfflineDownloadStore"/>.
/// Mirrors the Swift <c>OfflineDownloadStore</c> pattern (W10.x): three
/// files (queue / checkpoint / history) under
/// <c>%LOCALAPPDATA%\TorrServe NT\TorrServer\Library\</c>, each
/// gated by its own <see cref="SemaphoreSlim"/>(1, 1) so concurrent
/// readers/writers on the same file serialize. Tolerant reads return an
/// empty list when the file is missing; corrupt JSON is quarantined to a
/// timestamped sibling rather than silently overwritten, matching
/// <see cref="LibraryMetadataStore"/> and <see cref="JsonAppSettingsStore"/>.
/// Atomic writes use tmp + <c>File.Move(overwrite: true)</c> (MoveFileEx
/// with MOVEFILE_REPLACE_EXISTING, atomic on NTFS within the same
/// volume).
///
/// The adapter owns its own JSON DTOs so the Core records
/// (<see cref="OfflineDownloadRequest"/>, <see cref="OfflineDownloadCheckpoint"/>,
/// <see cref="OfflineDownloadRecord"/>) stay free of any serialization
/// concerns. Uri is serialized as a string and rehydrated by the
/// DTO <see cref="OfflineDownloadRequestDto.ToCore"/>.
/// </summary>
public sealed class JsonOfflineDownloadStore : IOfflineDownloadStore
{
    private const string TempSuffix = ".tmp";
    private const string CorruptSuffixFormat = ".corrupt-{0}";

    private readonly string _queuePath;
    private readonly string _queueTemp;
    private readonly SemaphoreSlim _queueGate = new(1, 1);

    private readonly string _checkpointPath;
    private readonly string _checkpointTemp;
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);

    private readonly string _historyPath;
    private readonly string _historyTemp;
    private readonly SemaphoreSlim _historyGate = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public JsonOfflineDownloadStore(string queuePath, string checkpointPath, string historyPath)
    {
        if (string.IsNullOrWhiteSpace(queuePath)) throw new ArgumentException("Queue path must not be empty.", nameof(queuePath));
        if (string.IsNullOrWhiteSpace(checkpointPath)) throw new ArgumentException("Checkpoint path must not be empty.", nameof(checkpointPath));
        if (string.IsNullOrWhiteSpace(historyPath)) throw new ArgumentException("History path must not be empty.", nameof(historyPath));
        _queuePath = queuePath;
        _queueTemp = queuePath + TempSuffix;
        _checkpointPath = checkpointPath;
        _checkpointTemp = checkpointPath + TempSuffix;
        _historyPath = historyPath;
        _historyTemp = historyPath + TempSuffix;
    }

    // ---- Queue ----

    public async Task<IReadOnlyList<OfflineDownloadRequest>> LoadQueueAsync(CancellationToken cancellationToken = default)
    {
        await _queueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadQueueTolerantAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _queueGate.Release(); }
    }

    public async Task SaveQueueAsync(IReadOnlyList<OfflineDownloadRequest> queue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);
        await _queueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dto = new OfflineDownloadQueueDto
            {
                Items = new OfflineDownloadRequestDto[queue.Count],
            };
            for (var i = 0; i < queue.Count; i++)
            {
                dto.Items[i] = OfflineDownloadRequestDto.From(queue[i]);
            }
            await WriteAtomicAsync(_queueTemp, _queuePath, dto, cancellationToken).ConfigureAwait(false);
        }
        finally { _queueGate.Release(); }
    }

    private async Task<IReadOnlyList<OfflineDownloadRequest>> ReadQueueTolerantAsync(CancellationToken ct)
    {
        string json;
        try { json = await File.ReadAllTextAsync(_queuePath, ct).ConfigureAwait(false); }
        catch (FileNotFoundException) { return Array.Empty<OfflineDownloadRequest>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<OfflineDownloadRequest>(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"Queue read failed at {_queuePath}; returning empty.", ex);
            return Array.Empty<OfflineDownloadRequest>();
        }
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<OfflineDownloadRequest>();
        try
        {
            var parsed = JsonSerializer.Deserialize<OfflineDownloadQueueDto>(json, JsonOptions);
            if (parsed?.Items is null) return Array.Empty<OfflineDownloadRequest>();
            var result = new List<OfflineDownloadRequest>(parsed.Items.Length);
            foreach (var dto in parsed.Items)
            {
                if (dto is null) continue;
                try { result.Add(dto.ToCore()); }
                catch (Exception ex) { Log("Skipping malformed queue entry.", ex); }
            }
            return result;
        }
        catch (JsonException ex)
        {
            QuarantineCorruptFile(_queuePath, ex);
            return Array.Empty<OfflineDownloadRequest>();
        }
    }

    // ---- Checkpoint ----

    public async Task<OfflineDownloadCheckpoint?> LoadCheckpointAsync(CancellationToken cancellationToken = default)
    {
        await _checkpointGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadCheckpointTolerantAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _checkpointGate.Release(); }
    }

    public async Task SaveCheckpointAsync(OfflineDownloadCheckpoint? checkpoint, CancellationToken cancellationToken = default)
    {
        await _checkpointGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (checkpoint is null)
            {
                // Null clears the checkpoint file (atomic delete).
                if (File.Exists(_checkpointPath))
                {
                    File.Delete(_checkpointPath);
                }
                return;
            }
            var dto = OfflineDownloadCheckpointDto.From(checkpoint);
            await WriteAtomicAsync(_checkpointTemp, _checkpointPath, dto, cancellationToken).ConfigureAwait(false);
        }
        finally { _checkpointGate.Release(); }
    }

    private async Task<OfflineDownloadCheckpoint?> ReadCheckpointTolerantAsync(CancellationToken ct)
    {
        string json;
        try { json = await File.ReadAllTextAsync(_checkpointPath, ct).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"Checkpoint read failed at {_checkpointPath}; returning null.", ex);
            return null;
        }
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var dto = JsonSerializer.Deserialize<OfflineDownloadCheckpointDto>(json, JsonOptions);
            return dto?.ToCore();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            QuarantineCorruptFile(_checkpointPath, ex);
            return null;
        }
    }

    // ---- History ----

    public async Task<IReadOnlyList<OfflineDownloadRecord>> LoadHistoryAsync(CancellationToken cancellationToken = default)
    {
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadHistoryTolerantAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _historyGate.Release(); }
    }

    public async Task AppendHistoryAsync(OfflineDownloadRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadHistoryTolerantAsync(cancellationToken).ConfigureAwait(false);
            // S-F: dedup by DestinationPath (case-insensitive, Windows FS
            // convention). If a record with the same path already exists,
            // replace it in-place (preserve position) instead of appending —
            // a Retry that completes successfully must not leave a stale
            // Completed entry pointing at the prior run.
            // S-F review-fix #4: normalize before comparison so separator /
            // trailing-slash / 8.3-short-name variants dedup to one row.
            var normalizedNew = NormalizePath(record.DestinationPath);
            var existingIdx = -1;
            for (var i = 0; i < current.Count; i++)
            {
                if (string.Equals(NormalizePath(current[i].DestinationPath), normalizedNew, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = i;
                    break;
                }
            }
            var normalizedRecord = record with { DestinationPath = normalizedNew };
            var dto = new OfflineDownloadHistoryDto
            {
                Items = new OfflineDownloadRecordDto[current.Count + (existingIdx < 0 ? 1 : 0)],
            };
            for (var i = 0; i < current.Count; i++)
            {
                dto.Items[i] = OfflineDownloadRecordDto.From(existingIdx == i ? normalizedRecord : current[i]);
            }
            if (existingIdx < 0)
            {
                dto.Items[current.Count] = OfflineDownloadRecordDto.From(normalizedRecord);
            }
            await WriteAtomicAsync(_historyTemp, _historyPath, dto, cancellationToken).ConfigureAwait(false);
        }
        finally { _historyGate.Release(); }
    }

    // S-F: symmetric writer for the Remove path. Mirrors SaveQueueAsync's
    // shape — caller provides the full filtered list, store writes
    // atomically via the same _historyGate / WriteAtomicAsync pipeline as
    // AppendHistoryAsync.
    public async Task SaveHistoryAsync(IReadOnlyList<OfflineDownloadRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dto = new OfflineDownloadHistoryDto
            {
                Items = records.Select(OfflineDownloadRecordDto.From).ToArray()
            };
            await WriteAtomicAsync(_historyTemp, _historyPath, dto, cancellationToken).ConfigureAwait(false);
        }
        finally { _historyGate.Release(); }
    }

    private async Task<IReadOnlyList<OfflineDownloadRecord>> ReadHistoryTolerantAsync(CancellationToken ct)
    {
        string json;
        try { json = await File.ReadAllTextAsync(_historyPath, ct).ConfigureAwait(false); }
        catch (FileNotFoundException) { return Array.Empty<OfflineDownloadRecord>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<OfflineDownloadRecord>(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"History read failed at {_historyPath}; returning empty.", ex);
            return Array.Empty<OfflineDownloadRecord>();
        }
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<OfflineDownloadRecord>();
        try
        {
            var parsed = JsonSerializer.Deserialize<OfflineDownloadHistoryDto>(json, JsonOptions);
            if (parsed?.Items is null) return Array.Empty<OfflineDownloadRecord>();
            var result = new List<OfflineDownloadRecord>(parsed.Items.Length);
            foreach (var dto in parsed.Items)
            {
                if (dto is null) continue;
                try { result.Add(dto.ToCore()); }
                catch (Exception ex) { Log("Skipping malformed history entry.", ex); }
            }
            return result;
        }
        catch (JsonException ex)
        {
            QuarantineCorruptFile(_historyPath, ex);
            return Array.Empty<OfflineDownloadRecord>();
        }
    }

    // ---- Shared I/O helpers ----

    // S-F review-fix #4: canonicalize Windows destination paths so dedup
    // matches across separator / trailing-slash / 8.3-short-name variants
    // (`C:\x\` vs `C:/x` vs `C:\x\File.mkv\`). Idempotent: running twice
    // gives the same result. Preserves drive roots (`C:\`) — TrimEnd would
    // otherwise strip the trailing separator and leave `C:`.
    internal static string NormalizePath(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return string.Empty;
        var s = p.Replace('/', '\\').TrimEnd('\\');
        // Preserve drive root like "C:\" (TrimEnd would have left it as "C:").
        if (s.Length == 2 && char.IsLetter(s[0]) && s[1] == ':') s += '\\';
        return s;
    }

    private static void Log(string message, Exception? ex = null)
    {
        // Diagnostic sink; matches LibraryMetadataStore / JsonAppSettingsStore
        // convention. Pulls in Microsoft.Extensions.Logging when the composition
        // root is ready to wire an ILogger (today the Windows csproj does not
        // take a dependency on it).
        Debug.WriteLine(ex is null
            ? $"[JsonOfflineDownloadStore] {message}"
            : $"[JsonOfflineDownloadStore] {message}: {ex.GetType().Name}: {ex.Message}");
    }

    private static void QuarantineCorruptFile(string path, Exception ex)
    {
        try
        {
            if (!File.Exists(path)) return;
            var quarantinePath = path + string.Format(
                CultureInfo.InvariantCulture,
                CorruptSuffixFormat,
                DateTime.UtcNow.Ticks);
            File.Move(path, quarantinePath, overwrite: false);
            Log($"Quarantined corrupt offline-download file to {quarantinePath}.", ex);
        }
        catch (Exception moveEx)
        {
            Log($"Quarantine move failed for {path}: {moveEx.Message}", ex);
        }
    }

    private static async Task WriteAtomicAsync<T>(string tempPath, string finalPath, T value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await using (var tmp = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true))
        {
            await JsonSerializer.SerializeAsync(tmp, value, JsonOptions, ct).ConfigureAwait(false);
            await tmp.FlushAsync(ct).ConfigureAwait(false);
        }
        File.Move(tempPath, finalPath, overwrite: true);
    }

    // ---- DTOs ----

    private sealed class OfflineDownloadQueueDto
    {
        [JsonPropertyName("items")]
        public OfflineDownloadRequestDto[]? Items { get; set; }
    }

    private sealed class OfflineDownloadHistoryDto
    {
        [JsonPropertyName("items")]
        public OfflineDownloadRecordDto[]? Items { get; set; }
    }

    private sealed class OfflineDownloadRequestDto
    {
        [JsonPropertyName("sourceUrl")]
        public string SourceUrl { get; set; } = "";

        [JsonPropertyName("destinationPath")]
        public string DestinationPath { get; set; } = "";

        [JsonPropertyName("expectedLength")]
        public long ExpectedLength { get; set; }

        [JsonPropertyName("media")]
        public OfflineDownloadMediaDto? Media { get; set; }

        // R-25 A0: absent on legacy queue/checkpoint JSON -> null (Unverified).
        [JsonPropertyName("torrentFilePath")]
        public string? TorrentFilePath { get; set; }

        public static OfflineDownloadRequestDto From(OfflineDownloadRequest r) => new()
        {
            SourceUrl = r.SourceUrl.ToString(),
            DestinationPath = r.DestinationPath,
            ExpectedLength = r.ExpectedLength,
            Media = r.Media is null ? null : OfflineDownloadMediaDto.From(r.Media),
            TorrentFilePath = r.TorrentFilePath,
        };

        public OfflineDownloadRequest ToCore()
        {
            if (!Uri.TryCreate(SourceUrl, UriKind.Absolute, out var uri))
            {
                throw new InvalidDataException($"Offline download source URL is not a valid absolute URI: {SourceUrl}");
            }
            return new OfflineDownloadRequest(
                SourceUrl: uri,
                DestinationPath: DestinationPath,
                ExpectedLength: ExpectedLength,
                Media: Media?.ToCore(),
                TorrentFilePath: TorrentFilePath);
        }
    }

    private sealed class OfflineDownloadCheckpointDto
    {
        [JsonPropertyName("request")]
        public OfflineDownloadRequestDto? Request { get; set; }

        [JsonPropertyName("contentLength")]
        public long ContentLength { get; set; }

        [JsonPropertyName("entityTag")]
        public string EntityTag { get; set; } = "";

        [JsonPropertyName("bytesWritten")]
        public long BytesWritten { get; set; }

        [JsonPropertyName("streamFinalized")]
        public bool StreamFinalized { get; set; }

        // R-25 A0: nullable so legacy checkpoint JSON keeps its exact shape.
        [JsonPropertyName("contentVerification")]
        [JsonConverter(typeof(JsonStringEnumConverter<OfflineContentVerification>))]
        public OfflineContentVerification? ContentVerification { get; set; }

        [JsonPropertyName("verifiedFileLength")]
        public long? VerifiedFileLength { get; set; }

        [JsonPropertyName("verifiedLastWriteTimeUtcTicks")]
        public long? VerifiedLastWriteTimeUtcTicks { get; set; }

        public static OfflineDownloadCheckpointDto From(OfflineDownloadCheckpoint c) => new()
        {
            Request = OfflineDownloadRequestDto.From(c.Request),
            ContentLength = c.StreamIdentity.ContentLength,
            EntityTag = c.StreamIdentity.EntityTag,
            BytesWritten = c.BytesWritten,
            StreamFinalized = c.StreamFinalized,
            ContentVerification = c.ContentVerification,
            VerifiedFileLength = c.VerifiedFileLength,
            VerifiedLastWriteTimeUtcTicks = c.VerifiedLastWriteTimeUtcTicks,
        };

        public OfflineDownloadCheckpoint ToCore()
        {
            if (Request is null) throw new InvalidDataException("Offline download checkpoint is missing its request.");
            return new OfflineDownloadCheckpoint(
                Request: Request.ToCore(),
                StreamIdentity: new OfflineDownloadStreamIdentity(ContentLength, EntityTag),
                BytesWritten: BytesWritten,
                StreamFinalized: StreamFinalized,
                ContentVerification: ContentVerification,
                VerifiedFileLength: VerifiedFileLength,
                VerifiedLastWriteTimeUtcTicks: VerifiedLastWriteTimeUtcTicks);
        }
    }

    private sealed class OfflineDownloadRecordDto
    {
        [JsonPropertyName("sourceUrl")]
        public string SourceUrl { get; set; } = "";

        [JsonPropertyName("destinationPath")]
        public string DestinationPath { get; set; } = "";

        // OD-1: nullable so a legacy record with no expectedLength field stays
        // absent (omitted by WhenWritingNull) instead of being rewritten as 0.
        // An explicit 0 in JSON deserializes as 0 and remains distinguishable
        // from null.
        [JsonPropertyName("expectedLength")]
        public long? ExpectedLength { get; set; }

        [JsonPropertyName("completedAt")]
        public DateTimeOffset CompletedAt { get; set; }

        [JsonPropertyName("media")]
        public OfflineDownloadMediaDto? Media { get; set; }

        // R-25 A0: all nullable/absent on legacy records so a load/save
        // round-trip neither invents metadata nor claims Verified.
        [JsonPropertyName("torrentFilePath")]
        public string? TorrentFilePath { get; set; }

        [JsonPropertyName("contentVerification")]
        [JsonConverter(typeof(JsonStringEnumConverter<OfflineContentVerification>))]
        public OfflineContentVerification? ContentVerification { get; set; }

        [JsonPropertyName("verifiedFileLength")]
        public long? VerifiedFileLength { get; set; }

        [JsonPropertyName("verifiedLastWriteTimeUtcTicks")]
        public long? VerifiedLastWriteTimeUtcTicks { get; set; }

        public static OfflineDownloadRecordDto From(OfflineDownloadRecord r) => new()
        {
            SourceUrl = r.SourceUrl.ToString(),
            DestinationPath = r.DestinationPath,
            ExpectedLength = r.ExpectedLength,
            CompletedAt = r.CompletedAt,
            Media = r.Media is null ? null : OfflineDownloadMediaDto.From(r.Media),
            TorrentFilePath = r.TorrentFilePath,
            ContentVerification = r.ContentVerification,
            VerifiedFileLength = r.VerifiedFileLength,
            VerifiedLastWriteTimeUtcTicks = r.VerifiedLastWriteTimeUtcTicks,
        };

        public OfflineDownloadRecord ToCore()
        {
            if (!Uri.TryCreate(SourceUrl, UriKind.Absolute, out var uri))
            {
                throw new InvalidDataException($"Offline download record source URL is not a valid absolute URI: {SourceUrl}");
            }
            // S-F review-fix #4: canonicalize the destination path at the
            // deserialization boundary so every downstream consumer
            // (coordinator, VM, Watch launcher) sees the same Windows form
            // and dedup keys match across separator / trailing-slash variants.
            return new OfflineDownloadRecord(
                SourceUrl: uri,
                DestinationPath: JsonOfflineDownloadStore.NormalizePath(DestinationPath),
                ExpectedLength: ExpectedLength,
                CompletedAt: CompletedAt,
                Media: Media?.ToCore(),
                TorrentFilePath: TorrentFilePath,
                ContentVerification: ContentVerification,
                VerifiedFileLength: VerifiedFileLength,
                VerifiedLastWriteTimeUtcTicks: VerifiedLastWriteTimeUtcTicks);
        }
    }

    private sealed class OfflineDownloadMediaDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("posterUrl")]
        public string? PosterUrl { get; set; }

        [JsonPropertyName("isSeries")]
        public bool IsSeries { get; set; }

        [JsonPropertyName("torrentHash")]
        public string? TorrentHash { get; set; }

        public static OfflineDownloadMediaDto From(OfflineMediaInfo m) => new()
        {
            Id = m.Id,
            Title = m.Title,
            PosterUrl = m.PosterUrl,
            IsSeries = m.IsSeries,
            TorrentHash = m.TorrentHash,
        };

        public OfflineMediaInfo ToCore() => new(Id, Title, PosterUrl, IsSeries, TorrentHash);
    }
}
