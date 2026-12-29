using System.Net;
using System.Net.Http;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class OfflineDownloadHttpContractTests
{
    [Fact]
    public void ParseContentRange_AcceptsValidRange()
    {
        var range = OfflineDownloadHttpContract.ParseContentRange("bytes 100-199/1000");

        Assert.NotNull(range);
        Assert.Equal(100, range!.Start);
        Assert.Equal(199, range.End);
        Assert.Equal(1000, range.TotalLength);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("items 0-1/2")]
    [InlineData("bytes 0-2/2")]
    [InlineData("bytes 5-4/10")]
    [InlineData("bytes -1-4/10")]
    public void ParseContentRange_RejectsInvalidValues(string? value)
    {
        Assert.Null(OfflineDownloadHttpContract.ParseContentRange(value));
    }

    [Fact]
    public void EnsureCompletedLength_AcceptsExactLength()
    {
        OfflineDownloadHttpContract.EnsureCompletedLength(1024, 1024);
    }

    [Fact]
    public void EnsureCompletedLength_RejectsMismatch()
    {
        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.EnsureCompletedLength(1023, 1024));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.Incomplete, error.Kind);
    }

    [Theory]
    [InlineData(0, 1024, 1024)]
    [InlineData(1000, 24, 1024)]
    [InlineData(1024, 0, 1024)]
    [InlineData(100, 0, 100)]
    [InlineData(0, 0, 0)]
    [InlineData(long.MaxValue - 1, 1, long.MaxValue)]
    [InlineData(long.MaxValue, 0, long.MaxValue)]
    public void EnsureChunkWithinExpectedLength_AllowsChunkUpToExpectedLength(
        long bytesWritten, int chunkLength, long expectedLength)
    {
        OfflineDownloadHttpContract.EnsureChunkWithinExpectedLength(bytesWritten, chunkLength, expectedLength);
    }

    [Fact]
    public void EnsureChunkWithinExpectedLength_RejectsChunkPastExpectedLength()
    {
        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.EnsureChunkWithinExpectedLength(1000, 25, 1024));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.ExceededExpectedLength, error.Kind);
    }

    [Theory]
    [InlineData(long.MaxValue, 1, long.MaxValue)]          // F-12: used to wrap negative and pass
    [InlineData(long.MaxValue - 10, 100, long.MaxValue)]   // F-12: used to wrap negative and pass
    [InlineData(long.MaxValue, int.MaxValue, long.MaxValue)]
    [InlineData(100, 1, 100)]                              // one byte past the boundary
    [InlineData(10, 1, 5)]                                 // bytesWritten already past expected
    [InlineData(0, 1, -1)]                                 // negative expected length
    [InlineData(0, 0, -1)]
    [InlineData(-1, 1, 10)]                                // negative bytesWritten
    [InlineData(0, -1, 10)]                                // negative chunk
    public void EnsureChunkWithinExpectedLength_RejectsOverflowAndInvalidBounds(
        long bytesWritten, int chunkLength, long expectedLength)
    {
        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.EnsureChunkWithinExpectedLength(bytesWritten, chunkLength, expectedLength));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.ExceededExpectedLength, error.Kind);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(1000L)] // checkpoint.BytesWritten == expectedLength: nothing left to resume
    [InlineData(1001L)]
    [InlineData(long.MaxValue)]
    public void ValidateResumeResponse_RejectsCheckpointOffsetOutsideFile(long requestedOffset)
    {
        var identity = new OfflineDownloadStreamIdentity(1000, "\"etag\"");
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent);

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateResumeResponse(response, requestedOffset, identity));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.InvalidResumeOffset, error.Kind);
    }

    [Fact]
    public void ValidateInitialResponse_AcceptsStrongEtagAndExactContentLength()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }),
        };
        response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
        response.Content.Headers.TryAddWithoutValidation("Content-Length", "4");
        response.Headers.TryAddWithoutValidation("ETag", "\"abc123\"");

        var identity = OfflineDownloadHttpContract.ValidateInitialResponse(response, 4);

        Assert.Equal(4, identity.ContentLength);
        Assert.Equal("\"abc123\"", identity.EntityTag);
    }

    [Theory]
    [InlineData("w/\"abc123\"")]
    [InlineData("")]
    public void ValidateInitialResponse_RejectsMissingOrWeakEtag(string etag)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }),
        };
        response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
        response.Content.Headers.TryAddWithoutValidation("Content-Length", "4");
        if (etag.Length > 0) response.Headers.TryAddWithoutValidation("ETag", etag);

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateInitialResponse(response, 4));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.MissingOrWeakEntityTag, error.Kind);
    }

    [Fact]
    public void ValidateInitialResponse_RejectsWrongContentLength()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }),
        };
        response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
        response.Headers.TryAddWithoutValidation("ETag", "\"abc123\"");
        response.Content.Headers.ContentLength = 5;

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateInitialResponse(response, 4));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.InvalidContentLength, error.Kind);
    }

    [Fact]
    public void ValidateInitialResponse_RejectsMissingAcceptRanges()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }),
        };
        response.Headers.TryAddWithoutValidation("ETag", "\"abc123\"");

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateInitialResponse(response, 4));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.ByteRangesUnsupported, error.Kind);
    }

    [Fact]
    public void ValidateInitialResponse_RejectsUnexpectedStatus()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new ByteArrayContent(Array.Empty<byte>()),
        };

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateInitialResponse(response, 4));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.UnexpectedStatus, error.Kind);
    }

    [Fact]
    public void ValidateResumeResponse_AcceptsExactRange()
    {
        var identity = new OfflineDownloadStreamIdentity(4, "\"etag\"");
        using var response = CreateResumeResponse("\"etag\"", "bytes 2-3/4", new byte[] { 3, 4 });

        var range = OfflineDownloadHttpContract.ValidateResumeResponse(response, 2, identity);

        Assert.Equal(new OfflineDownloadByteRange(2, 3, 4), range);
    }

    [Fact]
    public void ValidateResumeResponse_RejectsChangedEtag()
    {
        var identity = new OfflineDownloadStreamIdentity(4, "\"etag\"");
        using var response = CreateResumeResponse("\"other\"", "bytes 2-3/4", new byte[] { 3, 4 });

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateResumeResponse(response, 2, identity));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.EntityTagChanged, error.Kind);
    }

    [Theory]
    [InlineData("bytes 1-3/4", OfflineDownloadHttpContractErrorKind.UnexpectedContentRange)]
    [InlineData("bytes 2-3/5", OfflineDownloadHttpContractErrorKind.UnexpectedContentRange)]
    [InlineData("bytes nope", OfflineDownloadHttpContractErrorKind.InvalidContentRange)]
    public void ValidateResumeResponse_RejectsInvalidOrUnexpectedContentRange(
        string contentRange, OfflineDownloadHttpContractErrorKind expectedKind)
    {
        var identity = new OfflineDownloadStreamIdentity(4, "\"etag\"");
        using var response = CreateResumeResponse("\"etag\"", contentRange, new byte[] { 3, 4 });

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateResumeResponse(response, 2, identity));

        Assert.Equal(expectedKind, error.Kind);
    }

    [Fact]
    public void ValidateResumeResponse_RejectsServerIgnoredRange()
    {
        var identity = new OfflineDownloadStreamIdentity(4, "\"etag\"");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }),
        };

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateResumeResponse(response, 2, identity));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.ServerIgnoredRange, error.Kind);
    }

    [Fact]
    public void ValidateResumeResponse_RejectsWrongContentLength()
    {
        var identity = new OfflineDownloadStreamIdentity(4, "\"etag\"");
        using var response = CreateResumeResponse("\"etag\"", "bytes 2-3/4", new byte[] { 3, 4 });
        response.Content.Headers.ContentLength = 1;

        var error = Assert.Throws<OfflineDownloadHttpContractException>(
            () => OfflineDownloadHttpContract.ValidateResumeResponse(response, 2, identity));

        Assert.Equal(OfflineDownloadHttpContractErrorKind.InvalidContentLength, error.Kind);
    }

    private static HttpResponseMessage CreateResumeResponse(string etag, string contentRange, byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(body),
        };
        response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
        response.Headers.TryAddWithoutValidation("ETag", etag);
        response.Content.Headers.TryAddWithoutValidation("Content-Range", contentRange);
        response.Content.Headers.TryAddWithoutValidation("Content-Length", body.Length.ToString());
        return response;
    }
}
