namespace TorrServe.Core.Models;

public sealed record OfflineMediaInfo(string Id, string Title, string? PosterUrl, bool IsSeries, string? TorrentHash);

public sealed record OfflineDownloadRequest(
    Uri SourceUrl,
    string DestinationPath,
    long ExpectedLength,
    OfflineMediaInfo? Media = null,
    // OD-1: false only for legacy history rows whose record had no
    // expectedLength field. New downloads, queue and checkpoint entries
    // always keep the default true (their ExpectedLength came from HTTP).
    bool HasExpectedLength = true)
{
    public string PartialFilePath => DestinationPath + ".torrserve-part";
}

public sealed record OfflineDownloadStreamIdentity(long ContentLength, string EntityTag);
public sealed record OfflineDownloadCheckpoint(
    OfflineDownloadRequest Request,
    OfflineDownloadStreamIdentity StreamIdentity,
    long BytesWritten)
{
    public double FractionCompleted => Request.ExpectedLength <= 0 ? 0
        : Math.Clamp((double)BytesWritten / Request.ExpectedLength, 0, 1);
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
    OfflineMediaInfo? Media = null);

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
    DateTimeOffset? CompletedAt = null)
{
    public bool IsActive => Status is OfflineDownloadStatus.Preparing or OfflineDownloadStatus.Resuming
        or OfflineDownloadStatus.Downloading or OfflineDownloadStatus.Pausing or OfflineDownloadStatus.Cancelling;
    public OfflineDownloadCheckpoint? ResumableCheckpoint => Status is OfflineDownloadStatus.Paused or OfflineDownloadStatus.Failed
        ? Checkpoint : null;
}
