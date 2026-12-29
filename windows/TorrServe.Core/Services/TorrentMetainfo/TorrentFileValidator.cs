using System;
using TorrServe.Core.Services;

namespace TorrServe.Core.Services.TorrentMetainfo;

public sealed record TorrentFileValidationResult(
    bool IsValid,
    TorrentMetainfo? Metadata,
    TorrentAddError? Error,
    string Code,
    string Message);

/// <summary>
/// Single validation gate for untrusted .torrent bytes entering the app
/// (search download responses and the add flow). Structural bencode errors,
/// resource limits, v2/hybrid metadata and semantic metadata problems are
/// reported as typed <see cref="TorrentAddError"/> values instead of relying
/// on byte heuristics or exception message text.
/// </summary>
public static class TorrentFileValidator
{
    public const int MaxTorrentBytes = TorrentMetainfo.MaxTorrentBytes;

    public static TorrentFileValidationResult Validate(byte[]? torrentBytes, int maxBytes = MaxTorrentBytes)
    {
        if (torrentBytes is null || torrentBytes.Length == 0)
            return new(false, null, TorrentAddError.MalformedBencode, "empty-torrent", "The search source returned an empty torrent file.");
        if (maxBytes <= 0 || torrentBytes.Length > maxBytes)
            return new(false, null, TorrentAddError.ResourceLimit, "torrent-too-large", "The torrent file is too large.");
        try
        {
            var metadata = TorrentMetainfo.Parse(torrentBytes);
            return new(true, metadata, null, "valid", string.Empty);
        }
        catch (TorrentMetainfoFormatException error)
        {
            var diagnostic = TorrentAddDiagnostics.FromFormatReason(error.ReasonCode, TorrentAddStage.Validate);
            return new(false, null, diagnostic.Error, diagnostic.Code, diagnostic.Message);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Malformed input must never crash the add flow; fail closed.
            return new(false, null, TorrentAddError.Unexpected, "validator-failure", "The search source did not return a valid torrent file.");
        }
    }
}
