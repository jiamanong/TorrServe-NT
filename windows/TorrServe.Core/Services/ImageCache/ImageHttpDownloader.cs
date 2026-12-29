using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services;

public enum ImageDownloadFailure
{
    Network,
    Timeout,
    HttpStatus,
    TooLarge,
    UnsupportedContent,
}

public sealed class ImageDownloadException : Exception
{
    public ImageDownloadException(ImageDownloadFailure failure, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    public ImageDownloadFailure Failure { get; }
    public int? StatusCode { get; }

    /// <summary>Permanent HTTP failures (404/410/other 4xx except 408/429, and redirects) never use stale data.</summary>
    public bool IsPermanentHttpFailure
        => Failure == ImageDownloadFailure.HttpStatus && StatusCode is int code
           && ((code >= 300 && code < 400) || (code >= 400 && code < 500 && code != 408 && code != 429));
}

public sealed record ImageDownloadResult(
    byte[] Bytes,
    string Extension,
    string ContentType,
    DateTimeOffset ExpiresAtUtc,
    bool NoStore,
    bool MustRevalidate);

public interface IImageDownloader
{
    Task<ImageDownloadResult> DownloadAsync(ImageRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Typed client wrapper for TMDB image requests. Its HttpClient pipeline is
/// the only image pipeline wired with TmdbSecureDnsHttpHandler (PM-042).
/// </summary>
public sealed class TmdbImageClient
{
    public TmdbImageClient(HttpClient httpClient)
        => HttpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public HttpClient HttpClient { get; }
}

/// <summary>
/// Bounded image HTTP fetcher. image.tmdb.org goes through the PM-042
/// Secure DNS pipeline; other allowlisted image hosts use the normal HTTPS
/// HttpClient only. Responses are capped, content type is checked, and the
/// actual format is derived from magic bytes rather than the URL extension or
/// the Content-Type header alone.
/// </summary>
public sealed class ImageHttpDownloader : IImageDownloader
{
    private readonly TmdbImageClient _tmdbClient;
    private readonly HttpClient _otherClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxBytes;

    public ImageHttpDownloader(
        TmdbImageClient tmdbClient,
        HttpClient otherClient,
        TimeProvider? timeProvider = null,
        TimeSpan? requestTimeout = null,
        int maxBytes = ImageCachePolicy.MaxImageBytes)
    {
        _tmdbClient = tmdbClient ?? throw new ArgumentNullException(nameof(tmdbClient));
        _otherClient = otherClient ?? throw new ArgumentNullException(nameof(otherClient));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        if (_requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _maxBytes = maxBytes;
    }

    public async Task<ImageDownloadResult> DownloadAsync(ImageRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (!ImageCachePolicy.IsAllowedHost(request.Host))
            throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "Image host is not allowlisted.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        using var message = new HttpRequestMessage(HttpMethod.Get, request.Uri);
        message.Headers.Accept.ParseAdd("image/*");
        message.Headers.UserAgent.ParseAdd(AppIdentity.DownloadUserAgent);

        var client = string.Equals(request.Host, TmdbSecureDnsPolicy.ImageHost, StringComparison.OrdinalIgnoreCase)
            ? _tmdbClient.HttpClient
            : _otherClient;

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Image download was cancelled.", ex, cancellationToken);
        }
        catch (OperationCanceledException ex)
        {
            throw new ImageDownloadException(ImageDownloadFailure.Timeout, "The image request timed out.", inner: ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ImageDownloadException(ImageDownloadFailure.Network, "The image request failed.", inner: ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status != (int)HttpStatusCode.OK)
            {
                var failure = status is 408 or 429 or >= 500
                    ? ImageDownloadFailure.Network
                    : ImageDownloadFailure.HttpStatus;
                throw new ImageDownloadException(failure, $"The image server returned HTTP {status}.", status);
            }

            var headerContentType = response.Content.Headers.ContentType?.MediaType;
            if (!ImageCachePolicy.IsAllowedContentType(headerContentType))
                throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "The image response had an unsupported Content-Type.");

            if (response.Content.Headers.ContentLength is long declared)
            {
                if (declared <= 0)
                    throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "The image response was empty.");
                if (declared > _maxBytes)
                    throw new ImageDownloadException(ImageDownloadFailure.TooLarge, "The image response exceeded the allowed size.");
            }

            byte[] bytes;
            try
            {
                bytes = await ReadBoundedAsync(response.Content, _maxBytes, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Image download was cancelled.", ex, cancellationToken);
            }
            catch (OperationCanceledException ex)
            {
                throw new ImageDownloadException(ImageDownloadFailure.Timeout, "The image request timed out.", inner: ex);
            }
            catch (IOException ex) when (ex.Message.Contains("exceeded", StringComparison.OrdinalIgnoreCase))
            {
                throw new ImageDownloadException(ImageDownloadFailure.TooLarge, "The image response exceeded the allowed size.", inner: ex);
            }
            catch (IOException ex)
            {
                throw new ImageDownloadException(ImageDownloadFailure.Network, "The image response could not be read.", inner: ex);
            }

            if (bytes.Length == 0)
                throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "The image response was empty.");
            if (bytes.Length > _maxBytes)
                throw new ImageDownloadException(ImageDownloadFailure.TooLarge, "The image response exceeded the allowed size.");
            if (!ImageCachePolicy.TryClassifyImageBytes(bytes, out var extension, out var sniffedContentType))
                throw new ImageDownloadException(ImageDownloadFailure.UnsupportedContent, "The image response was not a supported raster image.");

            var cache = EvaluateCachePolicy(response, _timeProvider.GetUtcNow());
            return new ImageDownloadResult(bytes, extension, sniffedContentType, cache.ExpiresAtUtc, cache.NoStore, cache.MustRevalidate);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new ImageDownloadException(ImageDownloadFailure.TooLarge, "The image response exceeded the allowed size.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static (DateTimeOffset ExpiresAtUtc, bool NoStore, bool MustRevalidate) EvaluateCachePolicy(HttpResponseMessage response, DateTimeOffset now)
    {
        var cacheControl = response.Headers.CacheControl;
        var noStore = cacheControl?.NoStore == true;
        var noCache = cacheControl?.NoCache == true;
        var mustRevalidate = cacheControl?.MustRevalidate == true;
        if (noStore)
            return (now, true, true);

        TimeSpan ttl;
        if (noCache)
        {
            ttl = TimeSpan.Zero;
        }
        else if (cacheControl?.MaxAge is TimeSpan maxAge)
        {
            ttl = maxAge < TimeSpan.Zero ? TimeSpan.Zero : maxAge;
        }
        else if (response.Content.Headers.Expires is DateTimeOffset expires)
        {
            var baseline = response.Headers.Date ?? now;
            ttl = expires - baseline;
            if (ttl < TimeSpan.Zero) ttl = TimeSpan.Zero;
        }
        else
        {
            ttl = ImageCachePolicy.DefaultTtl;
        }

        if (ttl > ImageCachePolicy.MaxTtl) ttl = ImageCachePolicy.MaxTtl;
        return (now + ttl, false, mustRevalidate);
    }
}
