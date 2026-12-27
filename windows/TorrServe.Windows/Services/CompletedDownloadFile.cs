using System;
using System.IO;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// Single availability contract for a completed offline download: the file
/// exists, is a regular readable file, is not empty, and (when the record
/// declared an expected length) its length matches it. This mirrors
/// LibraryViewModel and Silicon OfflineDownloadManager.completedFileIsValid
/// and is the only predicate used by the Offline row, stale detection,
/// Purge, Watch and Reveal.
///
/// OD-1 legacy compatibility: records written before expectedLength existed
/// carry no value (<c>HasExpectedLength == false</c> / null ExpectedLength).
/// They are accepted when a non-empty file exists. The original size is
/// unknown for such records, so truncation cannot be detected; non-empty
/// existence is the only available evidence and is not a completeness proof.
///
/// A zero-byte file is never a valid completed download, whether the record
/// is legacy or declares expectedLength 0. An explicit expectedLength of 0
/// is treated as a declared zero-byte completion (invalid), not as absent
/// metadata. Known expectedLength &gt; 0 keeps D1 strict size equality.
/// </summary>
internal static class CompletedDownloadFile
{
    public static bool IsValid(string? path, long expectedLength, bool expectedLengthKnown)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
            {
                return false;
            }
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length <= 0)
            {
                return false;
            }
            if (!expectedLengthKnown)
            {
                // Legacy record: expected size unknown; any non-empty file
                // passes. Cannot detect truncation from absent metadata.
                return true;
            }
            return expectedLength > 0 && length == expectedLength;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Request-aware overload used by the row, OfflineViewModel, Watch and
    /// Reveal so they all share one decision. A null request carries no
    /// expectedLength metadata and falls back to the legacy rule.
    /// </summary>
    public static bool IsValid(string? path, OfflineDownloadRequest? request)
        => request is null
            ? IsValid(path, 0, expectedLengthKnown: false)
            : IsValid(path, request.ExpectedLength, request.HasExpectedLength);

    /// <summary>Modern records with a declared length keep the D1 exact-length check.</summary>
    public static bool IsValid(string? path, long expectedLength)
        => IsValid(path, expectedLength, expectedLengthKnown: true);
}
