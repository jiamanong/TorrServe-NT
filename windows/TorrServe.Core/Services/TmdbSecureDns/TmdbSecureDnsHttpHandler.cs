using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Core.Services;

/// <summary>
/// PM-042 HTTP handler for TMDB requests. The normal system route is always
/// tried first. Only when an eligible HTTPS GET to api.themoviedb.org or
/// image.tmdb.org fails with DNS/connect/timeout/connection-lost does the
/// handler resolve the host via DoH, then retries once over a pinned
/// connection that keeps TLS SNI and certificate hostname validation.
///
/// Ineligible hosts and all non-GET requests pass through untouched. A
/// failed fallback rethrows the original error; there is no retry loop.
/// </summary>
public sealed class TmdbSecureDnsHttpHandler : DelegatingHandler
{
    private readonly ITmdbSecureDnsResolver _resolver;
    private readonly Func<IReadOnlyList<IPAddress>, HttpMessageHandler> _pinnedHandlerFactory;
    private readonly long _maxResponseBytes;
    private readonly IBackendLogger _logger;

    public TmdbSecureDnsHttpHandler(
        ITmdbSecureDnsResolver resolver,
        Func<IReadOnlyList<IPAddress>, HttpMessageHandler>? pinnedHandlerFactory = null,
        long maxResponseBytes = TmdbSecureDnsPolicy.MaxResponseBytes,
        IBackendLogger? logger = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _pinnedHandlerFactory = pinnedHandlerFactory ?? TmdbSecureDnsTransport.CreatePinnedHandler;
        if (maxResponseBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxResponseBytes));
        _maxResponseBytes = maxResponseBytes;
        _logger = logger ?? NullBackendLogger.Instance;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.Content is not null
            || !TmdbSecureDnsPolicy.TryGetEligibleHost(request.RequestUri, request.Method, out var host))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(CloneRequest(request), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (TmdbSecureDnsPolicy.IsFallbackEligibleException(error, cancellationToken))
        {
            return await SendWithFallbackAsync(request, host, error, cancellationToken).ConfigureAwait(false);
        }
        return FinalizeResponse(request, response, lifetime: null);
    }

    private async Task<HttpResponseMessage> SendWithFallbackAsync(
        HttpRequestMessage request,
        string host,
        Exception originalError,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _logger.Warning("TmdbSecureDns", $"fallback activated host={host} error={originalError.GetType().Name}");

        TmdbDnsResolution resolution;
        try
        {
            resolution = await _resolver.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception resolverError)
        {
            if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
            _logger.Warning("TmdbSecureDns", $"fallback resolver failed host={host} kind={(resolverError as TmdbSecureDnsException)?.Failure.ToString() ?? resolverError.GetType().Name} elapsedMs={stopwatch.ElapsedMilliseconds}");
            throw RethrowOriginal(originalError);
        }
        if (resolution.Addresses is null || resolution.Addresses.Count == 0)
        {
            throw RethrowOriginal(originalError);
        }

        HttpMessageHandler pinnedHandler;
        try
        {
            pinnedHandler = _pinnedHandlerFactory(resolution.Addresses);
        }
        catch
        {
            throw RethrowOriginal(originalError);
        }

        var client = new HttpClient(pinnedHandler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        HttpResponseMessage response;
        try
        {
            using var attempt = CloneRequest(request);
            response = await client.SendAsync(attempt, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception attemptError)
        {
            client.Dispose();
            if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
            _logger.Warning("TmdbSecureDns", $"fallback attempt failed host={host} error={attemptError.GetType().Name} elapsedMs={stopwatch.ElapsedMilliseconds}");
            throw RethrowOriginal(originalError);
        }

        try
        {
            var finalized = FinalizeResponse(request, response, client);
            _logger.Information("TmdbSecureDns", $"fallback succeeded host={host} addresses={resolution.Addresses.Count} ttl={resolution.TtlSeconds} elapsedMs={stopwatch.ElapsedMilliseconds}");
            return finalized;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static Exception RethrowOriginal(Exception error)
    {
        ExceptionDispatchInfo.Capture(error).Throw();
        return error;
    }

    private HttpResponseMessage FinalizeResponse(HttpRequestMessage request, HttpResponseMessage response, IDisposable? lifetime)
    {
        try
        {
            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location;
                Uri? target = null;
                if (location is not null)
                    target = location.IsAbsoluteUri ? location : Uri.TryCreate(request.RequestUri, location, out var combined) ? combined : null;
                if (target is null || !IsSameOrigin(request.RequestUri!, target))
                {
                    response.Dispose();
                    lifetime?.Dispose();
                    throw new HttpRequestException("A cross-host redirect from TMDB was rejected.");
                }
                // Same-host redirects are returned to the caller as-is; the
                // TMDB client treats non-2xx responses as an HTTP error.
            }

            if (response.Content is null)
            {
                lifetime?.Dispose();
                return response;
            }
            if (response.Content.Headers.ContentLength is long declared && declared > _maxResponseBytes)
            {
                response.Dispose();
                lifetime?.Dispose();
                throw new IOException("The TMDB response exceeded the allowed size.");
            }
            return WrapResponse(response, lifetime);
        }
        catch
        {
            response.Dispose();
            lifetime?.Dispose();
            throw;
        }
    }

    private HttpResponseMessage WrapResponse(HttpResponseMessage response, IDisposable? lifetime)
    {
        var innerContent = response.Content!;
        var content = new CappedHttpContent(innerContent, _maxResponseBytes, lifetime);
        var wrapped = new HttpResponseMessage(response.StatusCode)
        {
            Version = response.Version,
            ReasonPhrase = response.ReasonPhrase,
            RequestMessage = response.RequestMessage,
            Content = content,
        };
        foreach (var header in response.Headers)
            wrapped.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return wrapped;
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
        => (int)statusCode is 301 or 302 or 303 or 307 or 308;

    private static bool IsSameOrigin(Uri requestUri, Uri target)
        => string.Equals(requestUri.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
           && string.Equals(requestUri.Host, target.Host, StringComparison.OrdinalIgnoreCase)
           && requestUri.Port == target.Port
           && string.IsNullOrEmpty(target.UserInfo);

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy,
        };
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in (IDictionary<string, object?>)source.Options)
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        return clone;
    }

    private sealed class CappedHttpContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly long _maxBytes;
        private readonly IDisposable? _lifetime;

        public CappedHttpContent(HttpContent inner, long maxBytes, IDisposable? lifetime)
        {
            _inner = inner;
            _maxBytes = maxBytes;
            _lifetime = lifetime;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new CappedReadStream(_inner.ReadAsStream(), _maxBytes, _lifetime));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new CappedReadStream(_inner.ReadAsStream(cancellationToken), _maxBytes, _lifetime));
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var source = new CappedReadStream(_inner.ReadAsStream(), _maxBytes, _lifetime);
            await source.CopyToAsync(stream).ConfigureAwait(false);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var source = new CappedReadStream(_inner.ReadAsStream(cancellationToken), _maxBytes, _lifetime);
            await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _lifetime?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class CappedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private readonly IDisposable? _lifetime;
        private long _read;
        private int _disposed;

        public CappedReadStream(Stream inner, long limit, IDisposable? lifetime)
        {
            _inner = inner;
            _limit = limit;
            _lifetime = lifetime;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var allowed = Allowed(count);
            if (allowed == 0) return 0;
            var read = _inner.Read(buffer, offset, allowed);
            Track(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var allowed = Allowed(buffer.Length);
            if (allowed == 0) return 0;
            var read = _inner.Read(buffer[..allowed]);
            Track(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var allowed = Allowed(buffer.Length);
            if (allowed == 0) return 0;
            var read = await _inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var allowed = Allowed(count);
            if (allowed == 0) return 0;
            var read = await _inner.ReadAsync(buffer, offset, allowed, cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }

        private int Allowed(int requested)
        {
            if (requested <= 0) return 0;
            var remaining = _limit - _read;
            if (remaining < 0) throw TooLarge();
            // Read one extra byte when the limit is reached so an exact-size
            // response still reaches EOF instead of failing on the next read.
            var max = Math.Min((long)requested, remaining + 1);
            return max <= 0 ? 0 : (int)Math.Min(max, int.MaxValue);
        }

        private void Track(int read)
        {
            if (read <= 0) return;
            _read += read;
            if (_read > _limit) throw TooLarge();
        }

        private static IOException TooLarge()
            => new("The TMDB response exceeded the allowed size.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _inner.Dispose();
                _lifetime?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
