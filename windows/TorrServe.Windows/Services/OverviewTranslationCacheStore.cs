using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// Port of macOS <c>OverviewTranslationCache</c>
/// (OverviewTranslationCache.swift): a <c>[String:String]</c> JSON file keyed
/// by <c>v1|provider|mediaID|target|sha256(source)</c>, keeping the same
/// on-disk shape and key format as the macOS cache. Writes are best-effort.
/// </summary>
public sealed class OverviewTranslationCacheStore
{
    private const int MaxEntries = 2000;

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<string> _order = new();
    private Dictionary<string, string>? _values;
    private bool _dirty;

    public OverviewTranslationCacheStore(string? path = null)
    {
        _path = path ?? DefaultPath();
    }

    public static string DefaultPath()
    {
        // Probe seam, same shape as JsonAppSettingsStore.DefaultPath.
        var probePath = Environment.GetEnvironmentVariable("TORRSERVE_TRANSLATION_CACHE_PATH");
        if (!string.IsNullOrWhiteSpace(probePath)) return probePath;
        return TorrServe.Windows.Composition.AppServices.GetAppDataFilePath(
            Path.Combine("Cache", "overview-translations.json"));
    }

    public async Task<string?> GetAsync(
        MetadataProvider provider,
        string? mediaId,
        string sourceText,
        string targetLanguage = "ru",
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var values = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return values.TryGetValue(Key(provider, mediaId, sourceText, targetLanguage), out var value)
                ? value
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        MetadataProvider provider,
        string? mediaId,
        string sourceText,
        string translation,
        string targetLanguage = "ru",
        CancellationToken cancellationToken = default)
    {
        var cleaned = translation?.Trim();
        if (string.IsNullOrEmpty(cleaned)) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var values = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var key = Key(provider, mediaId, sourceText, targetLanguage);
            if (!_dirty && values.TryGetValue(key, out var existing) && string.Equals(existing, cleaned, StringComparison.Ordinal))
            {
                return;
            }
            if (!values.ContainsKey(key))
            {
                _order.Enqueue(key);
            }
            values[key] = cleaned!;
            while (values.Count > MaxEntries && _order.Count > 0)
            {
                values.Remove(_order.Dequeue());
            }
            var temp = _path + ".tmp";
            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                // Serialize in FIFO order so the oldest key is first after reload.
                var ordered = new Dictionary<string, string>(_order.Count, StringComparer.Ordinal);
                foreach (var orderedKey in _order)
                {
                    if (values.TryGetValue(orderedKey, out var value)) ordered[orderedKey] = value;
                }
                foreach (var pair in values)
                {
                    if (!ordered.ContainsKey(pair.Key)) ordered[pair.Key] = pair.Value;
                }
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(ordered), cancellationToken)
                    .ConfigureAwait(false);
                File.Move(temp, _path, overwrite: true);
                _dirty = false;
            }
            catch (Exception)
            {
                // Best-effort cache: keep the in-memory copy warm and retry on the next save.
                _dirty = true;
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception)
                {
                    // Temp cleanup is best-effort.
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_values is not null) return _values;
        try
        {
            var staleTemp = _path + ".tmp";
            if (File.Exists(staleTemp)) File.Delete(staleTemp);
        }
        catch (Exception)
        {
            // Stale temp cleanup is best-effort.
        }
        try
        {
            if (File.Exists(_path))
            {
                var json = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
                var decoded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (decoded is not null)
                {
                    _order.Clear();
                    foreach (var key in decoded.Keys) _order.Enqueue(key);
                    while (decoded.Count > MaxEntries && _order.Count > 0)
                    {
                        decoded.Remove(_order.Dequeue());
                    }
                    _values = decoded;
                    return decoded;
                }
            }
        }
        catch (Exception)
        {
            // Missing or corrupt cache: start fresh.
        }
        _values = new Dictionary<string, string>(StringComparer.Ordinal);
        return _values;
    }

    private static string Key(
        MetadataProvider provider,
        string? mediaId,
        string sourceText,
        string targetLanguage)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceText))).ToLowerInvariant();
        return $"v1|{provider.ToString().ToLowerInvariant()}|{mediaId ?? "-"}|{targetLanguage}|{digest}";
    }
}
