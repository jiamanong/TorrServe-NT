using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Core.Services.TorrentMetainfo;

namespace TorrServe.Core.Services;

public sealed record JackettDownloadPayload(string? Magnet, byte[]? Torrent, string? FileName)
{
    public bool IsMagnet => Magnet is not null;
}

public sealed class JackettClient(HttpClient httpClient, IBackendLogger? logger = null) : IJackettClient
{
    private const int MaximumSearchBytes = 5_000_000;
    private const int MaximumTorrentBytes = 8_000_000;
    private const int MaxRedirects = 5;
    private const string MaxDataMessage = "Jackett returned too much data.";
    private const string TimeoutMessage = "Jackett did not respond in time. Check the address and try again.";
    private static readonly Regex ApiKeyQueryPattern = new(
        @"(?i)(?:jackett_)?api[_-]?key=[^&\s""'<>]+|passkey=[^&\s""'<>]+",
        RegexOptions.Compiled);
    private static readonly Regex UrlUserInfoPattern = new(
        @"(?i)\b([a-z][a-z0-9+.-]*://)([^/\s@""'<>]+)@",
        RegexOptions.Compiled);
    private static readonly Regex UrlQueryPattern = new(
        @"(?i)\b((?:https?|wss?)://[^\s?#""'<>]+)[?#][^\s""'<>]*",
        RegexOptions.Compiled);
    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreProcessingInstructions = true
    };

    public async Task<IReadOnlyList<TorrentSearchResult>> SearchAsync(JackettConfiguration configuration, string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Enter a search query.", nameof(query));
        var endpoints = JackettEndpointResolver.Resolve(configuration);
        var scope = endpoints.Scope;
        var normalizedQuery = query.Trim();
        // S4: Mac sets no explicit Jackett timeout, so spec fallback applies:
        // 15 s idle / 60 s overall. Requires HttpClient.Timeout = InfiniteTimeSpan
        // set in AppServices.
        using var timeout = HttpTimeoutPolicy.Start(httpClient, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60), cancellationToken);
        return await RunWithTimeoutAsync(timeout, cancellationToken, TorrentAddStage.Request, async () =>
        {
            HttpStatusCode? torznabRejected = null;
            var torznabUri = endpoints.BuildTorznabUri(("t", "search"), ("q", normalizedQuery), ("limit", "100"));
            var torznabSend = await SendAsync(torznabUri, scope, timeout, TorrentAddStage.Request).ConfigureAwait(false);
            using (var response = torznabSend.Response!)
            {
                if (response.IsSuccessStatusCode)
                {
                    var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, TorrentAddStage.Request).ConfigureAwait(false);
                    ThrowIfHtml(response, data, "Torznab XML", TorrentAddStage.Request);
                    ValidateResponse(configuration.ApiKey, data, TorrentAddStage.Request);
                    var results = ParseJackettXml(data, configuration.ApiKey, TorrentAddStage.Request);
                    return Order(results.Where(result => result.BestDownloadUrl is not null));
                }
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    torznabRejected = response.StatusCode;
                }
                else
                {
                    EnsureSuccess(response, TorrentAddStage.Request);
                }
            }

            // Jackett-compatible JSON API (used by compatible servers when Torznab is
            // disabled or protected by a different authentication policy).
            var jsonUri = endpoints.BuildJsonUri(("query", normalizedQuery));
            var jsonSend = await SendAsync(jsonUri, scope, timeout, TorrentAddStage.Request, "application/json").ConfigureAwait(false);
            using (var response = jsonSend.Response!)
            {
                if (response.StatusCode == HttpStatusCode.NotFound
                    && torznabRejected is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw CreateHttpError(torznabRejected.Value, endpointsProbed: false, TorrentAddStage.Request);
                EnsureSuccess(response, TorrentAddStage.Request, endpointsProbed: true);
                var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, TorrentAddStage.Request).ConfigureAwait(false);
                ThrowIfHtml(response, data, "Jackett JSON", TorrentAddStage.Request);
                ValidateResponse(configuration.ApiKey, data, TorrentAddStage.Request);
                var results = ParseJackettJson(data, configuration.ApiKey, TorrentAddStage.Request);
                return Order(results.Where(result => result.BestDownloadUrl is not null));
            }
        }).ConfigureAwait(false);
    }

    public async Task CheckAsync(JackettConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var endpoints = JackettEndpointResolver.Resolve(configuration);
        var scope = endpoints.Scope;
        // W12: CheckAsync owns 12 s idle; S4: SearchAsync 15 s idle / 60 s overall,
        // DownloadAsync 15 s idle / 30 s overall (spec fallback). Requires
        // HttpClient.Timeout = InfiniteTimeSpan set in AppServices.
        using var timeout = HttpTimeoutPolicy.Start(httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        await RunWithTimeoutAsync(timeout, cancellationToken, TorrentAddStage.Request, async () =>
        {
            HttpStatusCode? torznabRejected = null;
            var capsUri = endpoints.BuildTorznabUri(("t", "caps"));
            var capsSend = await SendAsync(capsUri, scope, timeout, TorrentAddStage.Request).ConfigureAwait(false);
            using (var response = capsSend.Response!)
            {
                if (response.IsSuccessStatusCode)
                {
                    var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, TorrentAddStage.Request).ConfigureAwait(false);
                    ThrowIfHtml(response, data, "Torznab caps", TorrentAddStage.Request);
                    ValidateResponse(configuration.ApiKey, data, TorrentAddStage.Request);
                    EnsureTorznabCaps(data, configuration.ApiKey, TorrentAddStage.Request);
                    return true;
                }
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    torznabRejected = response.StatusCode;
                }
                else
                {
                    EnsureSuccess(response, TorrentAddStage.Request);
                }
            }

            // Torznab is disabled or protected by a different authentication policy;
            // verify the Jackett-compatible JSON results endpoint instead of
            // accepting a bare HTTP status.
            var jsonUri = endpoints.BuildJsonUri();
            var jsonSend = await SendAsync(jsonUri, scope, timeout, TorrentAddStage.Request, "application/json").ConfigureAwait(false);
            using (var response = jsonSend.Response!)
            {
                if (response.StatusCode == HttpStatusCode.NotFound
                    && torznabRejected is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw CreateHttpError(torznabRejected.Value, endpointsProbed: false, TorrentAddStage.Request);
                EnsureSuccess(response, TorrentAddStage.Request, endpointsProbed: true);
                var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, TorrentAddStage.Request).ConfigureAwait(false);
                ThrowIfHtml(response, data, "Jackett JSON", TorrentAddStage.Request);
                ValidateResponse(configuration.ApiKey, data, TorrentAddStage.Request);
                _ = ParseJackettJson(data, configuration.ApiKey, TorrentAddStage.Request);
                return true;
            }
        }).ConfigureAwait(false);
    }

    public async Task<JackettDownloadPayload> DownloadAsync(JackettConfiguration configuration, TorrentSearchResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        var scope = JackettRequestScope.FromConfiguration(configuration);
        var uri = result.BestDownloadUrl
            ?? throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                TorrentAddError.InvalidMetadata, TorrentAddStage.Prepare, "missing-download-link",
                "The search source did not provide a torrent or magnet link.")));
        if (!uri.IsAbsoluteUri)
            throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                TorrentAddError.InvalidEndpoint, TorrentAddStage.Download, "relative-download-url",
                "The search source did not provide a torrent or magnet link.")));
        if (uri.Scheme.Equals("magnet", StringComparison.OrdinalIgnoreCase))
        {
            if (TorrentSearchIdentity.HashFromMagnet(uri) is null)
                throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                    TorrentAddError.OriginPolicy, TorrentAddStage.Download, "unsafe-magnet",
                    "The search result contains an unsafe magnet link.")));
            return new(uri.AbsoluteUri, null, null);
        }
        EnsureAllowed(uri, scope, TorrentAddStage.Download);
        // S4: spec fallback for download is 15 s idle / 30 s overall.
        using var timeout = HttpTimeoutPolicy.Start(httpClient, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), cancellationToken);
        return await RunWithTimeoutAsync(timeout, cancellationToken, TorrentAddStage.Download, async () =>
        {
            var send = await SendAsync(uri, scope, timeout, TorrentAddStage.Download, allowMagnetRedirect: true).ConfigureAwait(false);
            if (send.Magnet is not null) return new JackettDownloadPayload(send.Magnet.AbsoluteUri, null, null);
            using var response = send.Response!;
            EnsureSuccess(response, TorrentAddStage.Download);
            var data = await ReadBodyAsync(response, timeout, MaximumTorrentBytes, TorrentAddStage.Download).ConfigureAwait(false);
            ThrowIfHtml(response, data, "torrent file", TorrentAddStage.Download);
            ValidateResponse(null, data, TorrentAddStage.Download);
            var text = Encoding.UTF8.GetString(data).Trim();
            if (text.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(text, UriKind.Absolute, out var bodyMagnet) || TorrentSearchIdentity.HashFromMagnet(bodyMagnet) is null)
                    throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.OriginPolicy, TorrentAddStage.Download, "unsafe-magnet",
                        "The search source returned an unsafe magnet link.")));
                return new JackettDownloadPayload(text, null, null);
            }
            var validation = TorrentFileValidator.Validate(data, MaximumTorrentBytes);
            if (!validation.IsValid)
                throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                    validation.Error!.Value, TorrentAddStage.Validate, validation.Code, validation.Message)));
            return new JackettDownloadPayload(null, data, SafeFileName.SanitizeTorrentTitle(result.Title) + ".torrent");
        }).ConfigureAwait(false);
    }

    private readonly record struct SendResult(HttpResponseMessage? Response, Uri? Magnet);

    // Handler has AllowAutoRedirect = false; every hop (initial URL included) is
    // validated against the configured origin before it is sent. A magnet
    // redirect is accepted only during DownloadAsync and only when it carries a
    // valid BTIH.
    private async Task<SendResult> SendAsync(Uri initialUri, JackettRequestScope scope, HttpTimeoutPolicy timeout, TorrentAddStage stage, string? accept = null, bool allowMagnetRedirect = false)
    {
        var current = initialUri;
        var redirects = 0;
        while (true)
        {
            EnsureAllowed(current, scope, stage);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                if (!string.IsNullOrEmpty(accept)) request.Headers.Accept.ParseAdd(accept);
                var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                // S4: headers or redirect hops that keep returning bytes must not trip the idle timer.
                timeout.ResetIdle();
                var status = (int)response.StatusCode;
                if (status is not (301 or 302 or 303 or 307 or 308)) return new SendResult(response, null);
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null)
                    throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.Http, stage, "redirect-without-location",
                        "Jackett returned a redirect without a location.")));
                if (++redirects > MaxRedirects)
                    throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.ResourceLimit, stage, "redirect-limit",
                        "Jackett redirected too many times.")));
                if (location.IsAbsoluteUri && location.Scheme.Equals("magnet", StringComparison.OrdinalIgnoreCase))
                {
                    if (allowMagnetRedirect && TorrentSearchIdentity.HashFromMagnet(location) is not null)
                        return new SendResult(null, location);
                    throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.OriginPolicy, stage, "magnet-redirect-rejected",
                        "Jackett redirected to an unsupported or unsafe magnet link.")));
                }
                Uri next;
                try
                {
                    next = location.IsAbsoluteUri ? location : new Uri(current, location);
                }
                catch (UriFormatException)
                {
                    throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.InvalidEndpoint, stage, "invalid-redirect-url",
                        "Jackett returned an invalid redirect location.")));
                }
                EnsureAllowed(next, scope, stage, isRedirect: true);
                current = next;
            }
            catch (HttpRequestException error) when (error.StatusCode is null && !TorrentAddDiagnostics.TryGet(error, out _))
            {
                var diagnostic = TorrentAddDiagnostics.ClassifyTransport(error, stage, current);
                // Drop the inner exception: platform transport messages can embed
                // the request URL (including apikey=...) and would surface via ToString().
                throw Problem(TorrentAddDiagnostics.Http(diagnostic));
            }
        }
    }

    private void EnsureAllowed(Uri candidate, JackettRequestScope scope, TorrentAddStage stage, bool isRedirect = false)
    {
        var diagnostic = scope.ValidateHttpUri(candidate, stage, isRedirect);
        if (diagnostic is not null)
            throw Problem(TorrentAddDiagnostics.InvalidData(diagnostic));
    }

    private async Task<T> RunWithTimeoutAsync<T>(HttpTimeoutPolicy timeout, CancellationToken userToken, TorrentAddStage stage, Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!userToken.IsCancellationRequested && (timeout.IsIdleTimeout || timeout.IsResourceTimeout))
        {
            throw Problem(TorrentAddDiagnostics.Http(new TorrentDiagnostic(
                TorrentAddError.Timeout, stage, "timeout", TimeoutMessage), null, error));
        }
    }

    private TException Problem<TException>(TException exception) where TException : Exception
    {
        if (logger is not null && TorrentAddDiagnostics.TryGet(exception, out var diagnostic))
            logger.Warning("Jackett", diagnostic.DescribeForLog());
        return exception;
    }

    private async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, HttpTimeoutPolicy timeout, int maximumBytes, TorrentAddStage stage)
    {
        var message = stage == TorrentAddStage.Download ? "The torrent file is too large." : MaxDataMessage;
        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength.HasValue && declaredLength.Value > maximumBytes)
            throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(TorrentAddError.ResourceLimit, stage, "response-too-large", message)));
        timeout.ResetIdle();
        await using var raw = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var stream = timeout.WrapStream(raw);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (true)
        {
            var count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (buffer.Length + count > maximumBytes)
                throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(TorrentAddError.ResourceLimit, stage, "response-too-large", message)));
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private void ThrowIfHtml(HttpResponseMessage response, byte[] data, string expected, TorrentAddStage stage)
    {
        var text = Encoding.UTF8.GetString(data);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var htmlContentType = mediaType is not null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        var htmlBody = trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<body", StringComparison.OrdinalIgnoreCase);
        if (!htmlContentType && !htmlBody) return;
        var challenge = text.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase)
            || text.Contains("just a moment", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cf-chl", StringComparison.OrdinalIgnoreCase);
        var message = challenge
            ? $"Invalid API response — the server returned a Cloudflare challenge page instead of {expected}."
            : $"Invalid API response — the server returned an HTML page instead of {expected}.";
        throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
            TorrentAddError.Http, stage, challenge ? "cloudflare-challenge" : "html-response", message)));
    }

    private void EnsureTorznabCaps(byte[] data, string? apiKey, TorrentAddStage stage)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(data);
            using var reader = XmlReader.Create(stream, SafeXmlSettings);
            document = XDocument.Load(reader, LoadOptions.None);
        }
        catch (Exception error) when (error is XmlException or InvalidOperationException)
        {
            throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                TorrentAddError.Http, stage, "invalid-caps-xml",
                "Invalid API response — the server did not return valid Torznab caps XML.")));
        }
        if (document.Root is null)
            throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                TorrentAddError.Http, stage, "empty-caps-xml",
                "Invalid API response — the server returned empty Torznab caps XML.")));
        if (document.Root.Name.LocalName.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            var description = (string?)document.Root.Attribute("description") ?? "Jackett returned an error.";
            throw ServerError(SanitizeServerMessage(WebUtility.HtmlDecode(description), apiKey), stage);
        }
        if (!document.Root.Name.LocalName.Equals("caps", StringComparison.OrdinalIgnoreCase) || !document.Root.HasElements)
            throw Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                TorrentAddError.Http, stage, "not-caps",
                "Invalid API response — the server returned XML that is not Torznab caps.")));
    }

    private IReadOnlyList<TorrentSearchResult> ParseJackettXml(byte[] data, string? apiKey, TorrentAddStage stage)
    {
        try { return TorrentSearchResponseParser.ParseJackettXml(data); }
        catch (InvalidDataException error)
        {
            // Drop the inner exception: server-supplied error text may contain the key.
            throw ServerError(SanitizeServerMessage(error.Message, apiKey), stage);
        }
    }

    private IReadOnlyList<TorrentSearchResult> ParseJackettJson(byte[] data, string? apiKey, TorrentAddStage stage)
    {
        try { return TorrentSearchResponseParser.ParseJackettJson(data); }
        catch (InvalidDataException error)
        {
            throw ServerError(SanitizeServerMessage(error.Message, apiKey), stage);
        }
    }

    private InvalidDataException ServerError(string sanitizedMessage, TorrentAddStage stage)
    {
        var (error, message) = MapServerError(sanitizedMessage);
        return Problem(TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(error, stage, "server-error", message)));
    }

    private static TorrentSearchResult[] Order(IEnumerable<TorrentSearchResult> results) =>
        results.OrderByDescending(result => result.Seeders).ThenByDescending(result => result.PublishedAt ?? DateTimeOffset.MinValue).ToArray();

    private void ValidateResponse(string? apiKey, byte[] data, TorrentAddStage stage)
    {
        // Match the word "error" in XML-like bodies, not "<error": a prefixed element
        // such as <torznab:error> is still parsed into an error by the parser below.
        // Bencode torrents never start with '<', so their metadata cannot trigger this.
        var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.StartsWith('<') && text.Contains("error", StringComparison.OrdinalIgnoreCase))
        {
            try { _ = TorrentSearchResponseParser.ParseJackettXml(data); }
            catch (InvalidDataException error)
            {
                throw ServerError(SanitizeServerMessage(WebUtility.HtmlDecode(error.Message), apiKey), stage);
            }
        }
    }

    private static (TorrentAddError Error, string Message) MapServerError(string message) =>
        message.Contains("Invalid API Key", StringComparison.OrdinalIgnoreCase)
            ? (TorrentAddError.Authentication, "Authentication required — the server rejected the API key.")
            : (TorrentAddError.Http, message);

    // S4: server-supplied error text is shown in the UI; strip control/format chars,
    // cap length, and redact the API key (raw, URL-encoded, or in a key query) and
    // any URL userinfo.
    private static string SanitizeServerMessage(string message, string? apiKey)
    {
        var key = apiKey?.Trim();
        if (!string.IsNullOrEmpty(key))
        {
            message = message.Replace(key, "***", StringComparison.OrdinalIgnoreCase);
            var encodedKey = Uri.EscapeDataString(key);
            if (!string.Equals(encodedKey, key, StringComparison.Ordinal))
                message = message.Replace(encodedKey, "***", StringComparison.OrdinalIgnoreCase);
        }
        message = ApiKeyQueryPattern.Replace(message, "apikey=***");
        message = UrlUserInfoPattern.Replace(message, "$1***@");
        message = UrlQueryPattern.Replace(message, "$1?<redacted>");
        message = string.Concat(message.Where(character =>
            !char.IsControl(character) && char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format)).Trim();
        if (message.Length > 300) message = message[..(char.IsHighSurrogate(message[299]) ? 299 : 300)];
        return message.Length == 0 ? "Jackett returned an error." : message;
    }

    private void EnsureSuccess(HttpResponseMessage response, TorrentAddStage stage, bool endpointsProbed = false)
    {
        if (!response.IsSuccessStatusCode) throw CreateHttpError(response.StatusCode, endpointsProbed, stage);
    }

    private HttpRequestException CreateHttpError(HttpStatusCode status, bool endpointsProbed, TorrentAddStage stage)
    {
        var code = (int)status;
        var message = status switch
        {
            HttpStatusCode.Unauthorized => "Authentication required — the server returned HTTP 401. Check the API key.",
            HttpStatusCode.Forbidden => "Access denied — the server returned HTTP 403. Check the API key and server access rules.",
            HttpStatusCode.NotFound when endpointsProbed => "Endpoint not found — the server returned HTTP 404 for the expected Jackett API endpoints. Check the address.",
            HttpStatusCode.NotFound => "Endpoint not found — the server returned HTTP 404 for the expected Jackett API endpoint. Check the address.",
            HttpStatusCode.TooManyRequests => "The server is rate limiting requests (HTTP 429). Try again later.",
            _ when code >= 500 => $"Server error — the server returned HTTP {code}.",
            _ => $"Jackett returned HTTP {code}."
        };
        var error = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => TorrentAddError.Authentication,
            HttpStatusCode.NotFound => TorrentAddError.InvalidEndpoint,
            _ => TorrentAddError.Http,
        };
        return Problem(TorrentAddDiagnostics.Http(new TorrentDiagnostic(error, stage, $"http-{code}", message, code), status));
    }
}
