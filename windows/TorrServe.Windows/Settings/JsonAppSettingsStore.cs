using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

public sealed class JsonAppSettingsStore : IAppSettingsStore
{
    private const string TempSuffix = ".tmp";
    private const string CorruptSuffixFormat = ".corrupt-{0}";

    private readonly string _path;
    private readonly string _tempPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public JsonAppSettingsStore(string? path = null)
    {
        _path = path ?? DefaultPath();
        _tempPath = _path + TempSuffix;
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // F-01: no orphan .tmp cleanup here. WriteRawAsync opens the temp file
        // with FileMode.Create (so a leftover from a crashed write is
        // overwritten), and constructing the store must not mutate shared
        // state before the single-instance gate has confirmed this process is
        // primary.
    }

    public string StoragePath => _path;

    public static string DefaultPath()
    {
        // Probe seam: lets a throwaway verification run redirect reads/writes
        // (including the W11 language picker save) away from the real file.
        var probePath = Environment.GetEnvironmentVariable("TORRSERVE_SETTINGS_PATH");
        if (!string.IsNullOrWhiteSpace(probePath)) return probePath;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "TorrServe", "settings.json");
    }

    public async ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = await ReadRawTolerantAsync(cancellationToken).ConfigureAwait(false);
            if (!data.TryGetValue(key, out var token) || token is null) return default;
            try
            {
                if (token is JsonElement el) return el.Deserialize<T>(Options);
                return (T?)token;
            }
            catch (JsonException) { return default; }
            catch (InvalidOperationException) { return default; }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = await ReadRawStrictAsync(cancellationToken).ConfigureAwait(false);
            data[key] = value;
            await WriteRawAsync(data, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = await ReadRawStrictAsync(cancellationToken).ConfigureAwait(false);
            if (!data.Remove(key)) return; // no-op when key absent
            await WriteRawAsync(data, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    // Tolerant reader for GetAsync: swallows IOException without quarantine (transient I/O
    // is not provable corruption). Returns empty dict on JsonException — corruption is
    // handled by ReadRawStrictAsync on the next mutation.
    private async Task<Dictionary<string, object?>> ReadRawTolerantAsync(CancellationToken ct)
    {
        string json;
        try
        {
            json = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return new Dictionary<string, object?>(); }
        catch (DirectoryNotFoundException) { return new Dictionary<string, object?>(); }
        catch (OperationCanceledException) { throw; }
        catch (IOException) { return new Dictionary<string, object?>(); }
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object?>();
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, Options);
            return parsed is null
                ? new Dictionary<string, object?>()
                : parsed.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        }
        catch (JsonException) { return new Dictionary<string, object?>(); }
    }

    // Strict reader for SetAsync / RemoveAsync: refuses to overwrite an unreadable file.
    // IOException propagates to the caller (SettingsViewModel.SaveAsync shows error).
    // On JsonException: quarantine the file. If quarantine succeeds, rethrow the original
    // JsonException so the caller shows "Save failed: <parse error>". If quarantine fails,
    // throw IOException("Failed to quarantine ... Refusing to overwrite.") so the corrupt
    // file stays on disk and the caller shows the descriptive error.
    private async Task<Dictionary<string, object?>> ReadRawStrictAsync(CancellationToken ct)
    {
        string json;
        try
        {
            json = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return new Dictionary<string, object?>(); }
        catch (DirectoryNotFoundException) { return new Dictionary<string, object?>(); }
        // Any other IOException (sharing violation, disk error, AV lock) MUST propagate
        // so the mutation path cannot overwrite the file with stale data.
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object?>();
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, Options);
            return parsed is null
                ? new Dictionary<string, object?>()
                : parsed.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        }
        catch (JsonException ex)
        {
            // Quarantine the corrupt file FIRST. If quarantine fails, the corrupt file
            // stays in place — we MUST NOT silently write a new file over it.
            if (!TryQuarantineCorruptFile(ex))
            {
                throw new IOException($"Failed to quarantine corrupt settings file at {_path}. Refusing to overwrite.", ex);
            }
            // Quarantine succeeded; the corrupt bytes are preserved as .corrupt-{ticks}.
            // Surface the original JsonException so SettingsViewModel.SaveAsync shows
            // "Save failed: ..." instead of silently writing an empty dict over the file.
            throw;
        }
    }

    // Best-effort: returns true if the file was quarantined OR if no quarantine was needed
    // (file already gone). Returns false if the quarantine move itself failed — caller
    // MUST refuse to overwrite the corrupt file in that case.
    private bool TryQuarantineCorruptFile(JsonException ex)
    {
        try
        {
            if (!File.Exists(_path)) return true; // nothing to quarantine, treat as success
            var quarantinePath = _path + string.Format(
                CultureInfo.InvariantCulture,
                CorruptSuffixFormat,
                DateTime.UtcNow.Ticks);
            File.Move(_path, quarantinePath, overwrite: false);
            Debug.WriteLine($"[JsonAppSettingsStore] Quarantined corrupt settings file to {quarantinePath}: {ex.Message}");
            return true;
        }
        catch (Exception moveEx)
        {
            Debug.WriteLine($"[JsonAppSettingsStore] Quarantine move failed: {moveEx.Message} (original parse error: {ex.Message})");
            return false;
        }
    }

    // Atomic write: serialize to temp file, then File.Move(overwrite) replaces the target.
    // File.Move with overwrite uses MoveFileEx(MOVEFILE_REPLACE_EXISTING), atomic on NTFS
    // within the same volume. JsonSerializer.SerializeAsync writes UTF-8 with no BOM by
    // default (matches LibraryMetadataStore convention).
    private async Task WriteRawAsync(Dictionary<string, object?> data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using (var tmp = new FileStream(
            _tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true))
        {
            await JsonSerializer.SerializeAsync(tmp, data, Options, ct).ConfigureAwait(false);
            await tmp.FlushAsync(ct).ConfigureAwait(false);
        }
        File.Move(_tempPath, _path, overwrite: true);
    }
}
