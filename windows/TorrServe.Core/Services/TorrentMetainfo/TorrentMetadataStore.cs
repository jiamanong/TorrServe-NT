using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services.TorrentMetainfo;

/// <summary>
/// App-owned raw .torrent store. Files are keyed by the SHA-1 info-hash
/// computed from the captured bytes, so a file named for one torrent cannot
/// supply metadata for another. Writes are atomic (unique tmp + replace).
/// Corrupt or hash-mismatched files are quarantined, never trusted.
/// </summary>
public sealed class TorrentMetadataStore
{
    public const int MaxTorrentBytes = TorrentMetainfo.MaxTorrentBytes;
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TorrentMetadataStore(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Torrent metadata directory must not be empty.", nameof(directory));
        _directory = Path.GetFullPath(directory);
    }

    public string DirectoryPath => _directory;

    public string GetPath(string infoHash)
    {
        if (!TorrentMetainfo.IsValidInfoHashHex(infoHash))
            throw new ArgumentException("Info-hash must be 40 hexadecimal characters.", nameof(infoHash));
        return Path.Combine(_directory, infoHash.ToLowerInvariant() + ".torrent");
    }

    /// <summary>
    /// Parses and stores a v1 .torrent under its computed info-hash. Malformed
    /// and v2/hybrid payloads are rejected (return null) so they cannot enter
    /// the verified path. I/O failures propagate; callers decide whether
    /// capture failure may affect the upload.
    /// </summary>
    public async Task<TorrentMetainfo?> SaveAsync(byte[] torrentBytes, CancellationToken cancellationToken = default)
    {
        if (torrentBytes is null || torrentBytes.Length == 0 || torrentBytes.Length > MaxTorrentBytes)
            return null;
        TorrentMetainfo meta;
        try
        {
            meta = TorrentMetainfo.Parse(torrentBytes);
        }
        catch (TorrentMetainfoFormatException)
        {
            return null;
        }
        var path = GetPath(meta.InfoHash);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(
                    tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true))
                {
                    await stream.WriteAsync(torrentBytes, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (IOException) { }
            }
        }
        finally
        {
            _gate.Release();
        }
        return meta;
    }

    /// <summary>
    /// Loads metadata by hash. Returns null when the hash is invalid, the file
    /// is absent, or the file is corrupt/hash-mismatched (the corrupt file is
    /// quarantined to a timestamped sibling, never deleted).
    /// </summary>
    public async Task<TorrentMetainfo?> LoadAsync(string? infoHash, CancellationToken cancellationToken = default)
    {
        if (!TorrentMetainfo.IsValidInfoHashHex(infoHash))
            return null;
        var normalizedHash = infoHash!.ToLowerInvariant();
        var path = GetPath(normalizedHash);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TorrentMetadataStore] Read failed for {path}: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
            if (bytes.Length == 0 || bytes.Length > MaxTorrentBytes)
            {
                Quarantine(path, "invalid-size");
                return null;
            }
            TorrentMetainfo meta;
            try
            {
                meta = TorrentMetainfo.Parse(bytes);
            }
            catch (TorrentMetainfoFormatException ex)
            {
                Quarantine(path, ex.ReasonCode);
                return null;
            }
            if (!string.Equals(meta.InfoHash, normalizedHash, StringComparison.Ordinal))
            {
                Quarantine(path, "info-hash-mismatch");
                return null;
            }
            return meta;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Quarantine(string path, string reason)
    {
        try
        {
            if (!File.Exists(path)) return;
            var quarantinePath = path + ".corrupt-" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            File.Move(path, quarantinePath, overwrite: false);
            Debug.WriteLine($"[TorrentMetadataStore] Quarantined invalid metadata ({reason}) to {quarantinePath}.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TorrentMetadataStore] Quarantine failed for {path}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
