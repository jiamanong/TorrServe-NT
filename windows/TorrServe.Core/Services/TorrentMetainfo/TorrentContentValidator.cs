using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services.TorrentMetainfo;

public sealed record TorrentContentVerificationResult(
    OfflineContentVerification Status,
    string ReasonCode,
    string? Detail = null);

/// <summary>
/// R-25 Phase A0 strict per-file validator. A file is Verified only when
/// every piece intersecting it lies fully inside the file (alignment on both
/// ends or the torrent's final partial piece) and every such piece matches
/// the SHA-1 hash from the captured v1 .torrent. Boundary pieces, padding,
/// empty files, ambiguous mappings and missing/v2 metadata stay Unverified;
/// local size drift, truncation or a hash mismatch is Failed.
/// </summary>
public static class TorrentContentValidator
{
    private const int BufferSize = 1 << 20;

    public static async Task<TorrentContentVerificationResult> VerifyFileAsync(
        TorrentMetainfo? metadata,
        string? expectedInfoHash,
        string? torrentFilePath,
        long expectedLength,
        string localFilePath,
        CancellationToken cancellationToken = default)
    {
        if (metadata is null)
            return new(OfflineContentVerification.Unverified, "metadata-missing");
        if (!TorrentMetainfo.IsValidInfoHashHex(expectedInfoHash))
            return new(OfflineContentVerification.Unverified, "info-hash-invalid");
        if (!string.Equals(metadata.InfoHash, expectedInfoHash!.ToLowerInvariant(), StringComparison.Ordinal))
            return new(OfflineContentVerification.Unverified, "info-hash-mismatch");
        if (string.IsNullOrWhiteSpace(torrentFilePath))
            return new(OfflineContentVerification.Unverified, "torrent-path-missing");
        if (expectedLength <= 0)
            return new(OfflineContentVerification.Unverified, "length-invalid");

        var requestPath = torrentFilePath.Replace('\\', '/');
        if (requestPath.Contains('\0') || requestPath.StartsWith('/')
            || requestPath.Split('/').Length == 0 || Array.IndexOf(requestPath.Split('/'), "..") >= 0)
            return new(OfflineContentVerification.Unverified, "path-not-found");

        TorrentMetainfoFile? match = null;
        var matchCount = 0;
        var caseInsensitiveMatch = false;
        foreach (var file in metadata.Files)
        {
            if (string.Equals(file.FullPath, requestPath, StringComparison.Ordinal))
            {
                match = file;
                matchCount++;
            }
            else if (string.Equals(file.FullPath, requestPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(file.FullPath.Normalize(System.Text.NormalizationForm.FormC),
                    requestPath.Normalize(System.Text.NormalizationForm.FormC), StringComparison.OrdinalIgnoreCase))
            {
                caseInsensitiveMatch = true;
            }
        }
        if (matchCount == 0)
            return new(OfflineContentVerification.Unverified,
                caseInsensitiveMatch ? "path-case-mismatch" : "path-not-found");
        if (matchCount > 1 || match is null)
            return new(OfflineContentVerification.Unverified, "path-ambiguous");
        if (match.IsPadding)
            return new(OfflineContentVerification.Unverified, "padding-file");
        if (match.Length == 0)
            return new(OfflineContentVerification.Unverified, "empty-file");
        if (match.Length != expectedLength)
            return new(OfflineContentVerification.Unverified, "length-mismatch");

        var fileStart = match.Offset;
        var fileEnd = match.Offset + match.Length;
        var pieceLength = metadata.PieceLength;
        if (fileStart % pieceLength != 0)
            return new(OfflineContentVerification.Unverified, "boundary-start");
        if (fileEnd < metadata.TotalLength && fileEnd % pieceLength != 0)
            return new(OfflineContentVerification.Unverified, "boundary-end");

        var firstPiece = fileStart / pieceLength;
        var lastPiece = (fileEnd - 1) / pieceLength;
        if (firstPiece < 0 || lastPiece >= metadata.PieceCount || firstPiece > lastPiece)
            return new(OfflineContentVerification.Unverified, "piece-range-invalid");
        for (var pieceIndex = firstPiece; pieceIndex <= lastPiece; pieceIndex++)
        {
            var pieceStart = pieceIndex * pieceLength;
            var actualPieceLength = Math.Min(pieceLength, metadata.TotalLength - pieceStart);
            if (pieceStart < fileStart || pieceStart + actualPieceLength > fileEnd)
                return new(OfflineContentVerification.Unverified, "boundary-piece", $"piece {pieceIndex}");
        }

        try
        {
            var info = new FileInfo(localFilePath);
            if (!info.Exists)
                return new(OfflineContentVerification.Failed, "file-missing");
            if (info.Length != match.Length)
                return new(OfflineContentVerification.Failed, "file-size-mismatch");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(OfflineContentVerification.Failed, "file-read-error", ex.Message);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var digest = new byte[20];
        try
        {
            await using var stream = new FileStream(
                localFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                useAsync: true);
            for (var pieceIndex = firstPiece; pieceIndex <= lastPiece; pieceIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pieceStart = pieceIndex * pieceLength;
                var actualPieceLength = Math.Min(pieceLength, metadata.TotalLength - pieceStart);
                var localOffset = pieceStart - fileStart;
                long remaining = actualPieceLength;
                stream.Position = localOffset;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                        return new(OfflineContentVerification.Failed, "file-truncated", $"piece {pieceIndex}");
                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                }
                hash.GetHashAndReset(digest);
                if (!CryptographicOperations.FixedTimeEquals(digest, metadata.PieceHash((int)pieceIndex)))
                    return new(OfflineContentVerification.Failed, "piece-mismatch", $"piece {pieceIndex}");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(OfflineContentVerification.Failed, "file-read-error", ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return new(OfflineContentVerification.Verified, "verified");
    }
}
