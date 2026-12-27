using System;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using TorrServe.Core.Models;

using static TorrServe.Core.Services.OfflineDownloadHttpContractErrorKind;

namespace TorrServe.Core.Services;

/// <summary>
/// SP-24: pure HTTP response validators for the offline-download stream.
/// Mirrors macOS <c>OfflineDownloadHTTPContract.swift:58-174</c>: an initial
/// download must answer 200 with byte-range support, a matching Content-Length
/// and a strong ETag; a resume must answer 206 with the same ETag, an exact
/// Content-Range for the requested offset and a matching Content-Length.
/// Violations throw <see cref="OfflineDownloadHttpContractException"/> so the
/// coordinator fails closed before reading the body and keeps the partial +
/// checkpoint for Retry (A-NEW-04). No I/O, no DI.
/// </summary>
public enum OfflineDownloadHttpContractErrorKind
{
    InvalidExpectedLength,
    InvalidResumeOffset,
    UnexpectedStatus,
    ServerIgnoredRange,
    RangeNotSatisfiable,
    ByteRangesUnsupported,
    MissingOrWeakEntityTag,
    EntityTagChanged,
    InvalidContentLength,
    InvalidContentRange,
    UnexpectedContentRange,
    ExceededExpectedLength,
    Incomplete,
}

public sealed class OfflineDownloadHttpContractException : Exception
{
    public OfflineDownloadHttpContractErrorKind Kind { get; }

    public OfflineDownloadHttpContractException(OfflineDownloadHttpContractErrorKind kind, string message)
        : base(message)
        => Kind = kind;
}

public static class OfflineDownloadHttpContract
{
    private const string Missing = "<missing>";

    public static OfflineDownloadStreamIdentity ValidateInitialResponse(HttpResponseMessage response, long expectedLength)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (expectedLength <= 0)
            throw Fail(InvalidExpectedLength, $"Invalid expected file length: {expectedLength}.");
        if ((int)response.StatusCode != 200)
            throw Fail(UnexpectedStatus, $"TorrServer returned HTTP {(int)response.StatusCode}; expected HTTP 200.");

        ValidateByteRangeSupport(response);
        ValidateContentLength(response, expectedLength);

        // Silicon stores the raw header value as-is: any non-empty value that
        // is not weak is accepted, quoted or not.
        var entityTag = ReadHeader(response.Headers, "ETag");
        if (string.IsNullOrEmpty(entityTag)
            || entityTag.StartsWith("w/", StringComparison.OrdinalIgnoreCase))
        {
            throw Fail(MissingOrWeakEntityTag, "TorrServer did not return a strong ETag for the file.");
        }

        return new OfflineDownloadStreamIdentity(expectedLength, entityTag);
    }

    public static OfflineDownloadByteRange ValidateResumeResponse(
        HttpResponseMessage response,
        long requestedOffset,
        OfflineDownloadStreamIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(identity);
        if (requestedOffset <= 0 || requestedOffset >= identity.ContentLength)
            throw Fail(InvalidResumeOffset, $"Resume offset {requestedOffset} is outside the file length {identity.ContentLength}.");

        switch ((int)response.StatusCode)
        {
            case 206:
                break;
            case 200:
                throw Fail(ServerIgnoredRange, "TorrServer ignored the byte range and returned the complete file.");
            case 416:
                throw Fail(RangeNotSatisfiable, "TorrServer rejected the requested byte range.");
            default:
                throw Fail(UnexpectedStatus, $"TorrServer returned HTTP {(int)response.StatusCode}; expected HTTP 206.");
        }

        ValidateByteRangeSupport(response);

        var actualEntityTag = ReadHeader(response.Headers, "ETag");
        if (!string.Equals(actualEntityTag, identity.EntityTag, StringComparison.Ordinal))
            throw Fail(EntityTagChanged, $"The stream ETag changed from {identity.EntityTag} to {actualEntityTag ?? Missing}.");

        var expectedRange = new OfflineDownloadByteRange(requestedOffset, identity.ContentLength - 1, identity.ContentLength);
        var contentRangeValue = ReadHeader(response.Content.Headers, "Content-Range");
        var actualRange = ParseContentRange(contentRangeValue);
        if (actualRange is null)
            throw Fail(InvalidContentRange, $"Invalid Content-Range: {contentRangeValue ?? Missing}.");
        if (actualRange != expectedRange)
            throw Fail(UnexpectedContentRange, $"Unexpected Content-Range {actualRange}; expected {expectedRange}.");

        ValidateContentLength(response, identity.ContentLength - requestedOffset);
        return actualRange;
    }

    public static OfflineDownloadByteRange? ParseContentRange(string? value)
    {
        if (value is null) return null;
        var normalized = value.Trim();
        const string prefix = "bytes ";
        if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        var rangeAndTotal = normalized.Substring(prefix.Length).Split('/');
        if (rangeAndTotal.Length != 2) return null;
        if (!TryParseLength(rangeAndTotal[1], out var totalLength)) return null;

        var bounds = rangeAndTotal[0].Split('-');
        if (bounds.Length != 2) return null;
        if (!TryParseLength(bounds[0], out var start) || !TryParseLength(bounds[1], out var end)) return null;
        if (start < 0 || end < start || totalLength <= end) return null;

        return new OfflineDownloadByteRange(start, end, totalLength);
    }

    /// <summary>SP-25 / F-12: reject a chunk that would push the partial past the expected length.</summary>
    public static void EnsureChunkWithinExpectedLength(long bytesWritten, int chunkLength, long expectedLength)
    {
        // F-12: compare the remaining budget instead of summing bytesWritten +
        // chunkLength, which could wrap negative near long.MaxValue and slip
        // past the check.
        if (bytesWritten < 0
            || chunkLength < 0
            || expectedLength < 0
            || bytesWritten > expectedLength
            || chunkLength > expectedLength - bytesWritten)
        {
            throw Fail(
                ExceededExpectedLength,
                $"TorrServer sent {(decimal)bytesWritten + chunkLength} bytes for a file expected to contain {expectedLength}.");
        }
    }

    /// <summary>SP-25: the partial may only be published when exactly the expected bytes arrived.</summary>
    public static void EnsureCompletedLength(long bytesWritten, long expectedLength)
    {
        if (bytesWritten != expectedLength)
            throw Fail(Incomplete, $"The download ended after {bytesWritten} of {expectedLength} bytes.");
    }

    private static void ValidateByteRangeSupport(HttpResponseMessage response)
    {
        var raw = ReadHeader(response.Headers, "Accept-Ranges");
        var supported = raw is not null
            && raw.Split(',').Any(v => string.Equals(v.Trim(), "bytes", StringComparison.OrdinalIgnoreCase));
        if (!supported)
            throw Fail(ByteRangesUnsupported, "TorrServer did not advertise byte-range support.");
    }

    private static void ValidateContentLength(HttpResponseMessage response, long expected)
    {
        var raw = ReadHeader(response.Content.Headers, "Content-Length");
        if (raw is null || !TryParseLength(raw, out var actual) || actual != expected)
            throw Fail(InvalidContentLength, $"Invalid Content-Length {raw ?? Missing}; expected {expected}.");
    }

    private static string? ReadHeader(HttpHeaders headers, string name)
    {
        if (!headers.TryGetValues(name, out var values)) return null;
        var raw = string.Join(",", values).Trim();
        return raw.Length == 0 ? null : raw;
    }

    private static bool TryParseLength(string value, out long result)
        => long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out result);

    private static OfflineDownloadHttpContractException Fail(OfflineDownloadHttpContractErrorKind kind, string message)
        => new(kind, message);
}
