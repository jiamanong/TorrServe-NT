namespace TorrServe.Core.Models;

public sealed record OfflineMediaInfo(string Id, string Title, string? PosterUrl, bool IsSeries, string? TorrentHash);

/// <summary>
/// R-25 Phase A0 strict: outcome of independent torrent piece-hash content
/// verification. Verified is produced only by full-piece SHA-1 checks against
/// captured .torrent metadata; unverifiable cases stay Unverified and hash
/// mismatches are Failed. HTTP status, size, ETag and StreamFinalized are not
/// substitutes for this value.
/// </summary>
public enum OfflineContentVerification
{
    Unverified,
    Verified,
    Failed,
}

public sealed record OfflineDownloadRequest(
    Uri SourceUrl,
    string DestinationPath,
    long ExpectedLength,
    OfflineMediaInfo? Media = null,
    // OD-1: false only for legacy history rows whose record had no
    // expectedLength field. New downloads, queue and checkpoint entries
    // always keep the default true (their ExpectedLength came from HTTP).
    bool HasExpectedLength = true,
    // R-25 A0: TorrServer file_stats.path recorded at enqueue time. Mapping to
    // info.files uses this path plus ExpectedLength, never TorrentFile.Id.
    // Legacy queue/checkpoint JSON has no value -> verification stays Unverified.
    string? TorrentFilePath = null)
{
    public string PartialFilePath => DestinationPath + ".torrserve-part";
}

public sealed record OfflineDownloadStreamIdentity(long ContentLength, string EntityTag);
public sealed record OfflineDownloadCheckpoint(
    OfflineDownloadRequest Request,
    OfflineDownloadStreamIdentity StreamIdentity,
    long BytesWritten,
    // Set only after the live stream reaches clean EOF, flushes and matches
    // the expected local file length; legacy checkpoints default to false.
    bool StreamFinalized = false,
    // R-25 A0: null only for legacy checkpoints that predate piece-hash
    // verification; treat null as Unverified, never as Verified.
    OfflineContentVerification? ContentVerification = null,
    long? VerifiedFileLength = null,
    long? VerifiedLastWriteTimeUtcTicks = null)
{
    public double FractionCompleted => Request.ExpectedLength <= 0 ? 0
        : Math.Clamp((double)BytesWritten / Request.ExpectedLength, 0, 1);
    public bool ContentVerified => ContentVerification == OfflineContentVerification.Verified;
}

/// <summary>
/// Persisted offline completion. <paramref name="ExpectedLength"/> is null
/// only for legacy records written before the field existed; an explicit 0
/// stays 0 and is NOT treated as a legacy record (zero-byte completions are
/// never valid). Absence must survive a load/save round-trip so reading the
/// history never invents metadata.
/// </summary>
public sealed record OfflineDownloadRecord(
    Uri SourceUrl,
    string DestinationPath,
    long? ExpectedLength,
    DateTimeOffset CompletedAt,
    OfflineMediaInfo? Media = null,
    // R-25 A0: retained so a Retry of a Completed row can verify again.
    string? TorrentFilePath = null,
    // R-25 A0: null only on legacy records; absence means Unverified.
    OfflineContentVerification? ContentVerification = null,
    long? VerifiedFileLength = null,
    long? VerifiedLastWriteTimeUtcTicks = null)
{
    public bool ContentVerified => ContentVerification == OfflineContentVerification.Verified;
}

public sealed record OfflineDownloadByteRange(long Start, long End, long TotalLength);

public enum OfflineDownloadStatus
{
    Idle, Queued, Preparing, Resuming, Downloading, Pausing, Paused,
    Cancelling, Completed, Cancelled, Failed
}

public sealed record OfflineDownloadProgress(string DestinationPath, long BytesWritten, long TotalBytes)
{
    public string PartialFilePath => DestinationPath + ".torrserve-part";
    public double FractionCompleted => TotalBytes <= 0 ? 0 : Math.Clamp((double)BytesWritten / TotalBytes, 0, 1);
}

public sealed record OfflineDownloadSnapshot(
    OfflineDownloadStatus Status,
    OfflineDownloadRequest? Request = null,
    OfflineDownloadCheckpoint? Checkpoint = null,
    OfflineDownloadProgress? Progress = null,
    string? Error = null,
    string? CompletedPath = null,
    DateTimeOffset? CompletedAt = null,
    OfflineContentVerification ContentVerification = OfflineContentVerification.Unverified)
{
    public bool IsActive => Status is OfflineDownloadStatus.Preparing or OfflineDownloadStatus.Resuming
        or OfflineDownloadStatus.Downloading or OfflineDownloadStatus.Pausing or OfflineDownloadStatus.Cancelling;
    public OfflineDownloadCheckpoint? ResumableCheckpoint => Status is OfflineDownloadStatus.Paused or OfflineDownloadStatus.Failed
        ? Checkpoint : null;
}
