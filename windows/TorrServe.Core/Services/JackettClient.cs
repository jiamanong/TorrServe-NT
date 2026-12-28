using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public sealed record JackettDownloadPayload(string? Magnet, byte[]? Torrent, string? FileName)
{
    public bool IsMagnet => Magnet is not null;
}

public sealed class JackettClient(HttpClient httpClient) : IJackettClient
{
    private const int MaximumSearchBytes = 5_000_000;
    private const int MaximumTorrentBytes = 8_000_000;
    private const int MaxRedirects = 5;
    private static readonly Regex ApiKeyQueryPattern = new(@"apikey=[^&\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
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
        var normalizedQuery = query.Trim();
        // S4: Mac sets no explicit Jackett timeout, so spec fallback applies:
        // 15 s idle / 60 s overall. Requires HttpClient.Timeout = InfiniteTimeSpan
        // set in AppServices.
        using var timeout = HttpTimeoutPolicy.Start(httpClient, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60), cancellationToken);

        HttpStatusCode? torznabRejected = null;
        var torznabUri = endpoints.BuildTorznabUri(("t", "search"), ("q", normalizedQuery), ("limit", "100"));
        using (var response = await SendSameOriginAsync(torznabUri, timeout).ConfigureAwait(false))
        {
            if (response.IsSuccessStatusCode)
            {
                var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, "Jackett returned too much data.").ConfigureAwait(false);
                ThrowIfHtml(response, data, "Torznab XML");
                ValidateResponse(configuration.ApiKey, data);
                var results = ParseJackettXml(data, configuration.ApiKey);
                return Order(results.Where(result => result.BestDownloadUrl is not null));
            }
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                torznabRejected = response.StatusCode;
            }
            else
            {
                EnsureSuccess(response);
            }
        }

        // Jackett-compatible JSON API (used by compatible servers when Torznab is
        // disabled or protected by a different authentication policy).
        var jsonUri = endpoints.BuildJsonUri(("query", normalizedQuery));
        using (var response = await SendSameOriginAsync(jsonUri, timeout, "application/json").ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.NotFound
                && torznabRejected is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw CreateHttpError(torznabRejected.Value, endpointsProbed: false);
            EnsureSuccess(response, endpointsProbed: true);
            var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, "Jackett returned too much data.").ConfigureAwait(false);
            ThrowIfHtml(response, data, "Jackett JSON");
            ValidateResponse(configuration.ApiKey, data);
            var results = ParseJackettJson(data, configuration.ApiKey);
            return Order(results.Where(result => result.BestDownloadUrl is not null));
        }
    }

    public async Task CheckAsync(JackettConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var endpoints = JackettEndpointResolver.Resolve(configuration);
        // W12: CheckAsync owns 12 s idle; S4: SearchAsync 15 s idle / 60 s overall,
        // DownloadAsync 15 s idle / 30 s overall (spec fallback). Requires
        // HttpClient.Timeout = InfiniteTimeSpan set in AppServices.
        using var timeout = HttpTimeoutPolicy.Start(httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);

        HttpStatusCode? torznabRejected = null;
        var capsUri = endpoints.BuildTorznabUri(("t", "caps"));
        using (var response = await SendSameOriginAsync(capsUri, timeout).ConfigureAwait(false))
        {
            if (response.IsSuccessStatusCode)
            {
                var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, "Jackett returned too much data.").ConfigureAwait(false);
                ThrowIfHtml(response, data, "Torznab caps");
                ValidateResponse(configuration.ApiKey, data);
                EnsureTorznabCaps(data, configuration.ApiKey);
                return;
            }
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                torznabRejected = response.StatusCode;
            }
            else
            {
                EnsureSuccess(response);
            }
        }

        // Torznab is disabled or protected by a different authentication policy;
        // verify the Jackett-compatible JSON results endpoint instead of
        // accepting a bare HTTP status.
        var jsonUri = endpoints.BuildJsonUri();
        using (var response = await SendSameOriginAsync(jsonUri, timeout, "application/json").ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.NotFound
                && torznabRejected is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw CreateHttpError(torznabRejected.Value, endpointsProbed: false);
            EnsureSuccess(response, endpointsProbed: true);
            var data = await ReadBodyAsync(response, timeout, MaximumSearchBytes, "Jackett returned too much data.").ConfigureAwait(false);
            ThrowIfHtml(response, data, "Jackett JSON");
            ValidateResponse(configuration.ApiKey, data);
            _ = ParseJackettJson(data, configuration.ApiKey);
        }
    }

    public async Task<JackettDownloadPayload> DownloadAsync(TorrentSearchResult result, CancellationToken cancellationToken = default)
    {
        var uri = result.BestDownloadUrl ?? throw new InvalidDataException("The search source did not provide a torrent or magnet link.");
        if (uri.Scheme.Equals("magnet", StringComparison.OrdinalIgnoreCase)) return new(uri.AbsoluteUri, null, null);
        if (!uri.IsAbsoluteUri) throw new InvalidDataException("The search source did not provide a torrent or magnet link.");
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The search source did not provide a torrent or magnet link.");
        // S4: spec fallback for download is 15 s idle / 30 s overall.
        using var timeout = HttpTimeoutPolicy.Start(httpClient, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), cancellationToken);
        using var response = await SendSameOriginAsync(uri, timeout).ConfigureAwait(false);
        EnsureSuccess(response);
        var data = await ReadBodyAsync(response, timeout, MaximumTorrentBytes, "The torrent file is too large.").ConfigureAwait(false);
        ValidateResponse(null, data);
        var text = Encoding.UTF8.GetString(data).Trim();
        if (text.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return new(text, null, null);
        if (data.Length <= 16) throw new InvalidDataException("The search source returned an empty torrent file.");
        if (!LooksLikeTorrentFile(data)) throw new InvalidDataException("The search source did not return a valid torrent file.");
        return new(null, data, SafeFileName.SanitizeTorrentTitle(result.Title) + ".torrent");
    }

    // Handler has AllowAutoRedirect = false; redirects are followed manually and
    // must keep the same scheme, host and port as the initial request.
    private async Task<HttpResponseMessage> SendSameOriginAsync(Uri initialUri, HttpTimeoutPolicy timeout, string? accept = null)
    {
        var current = initialUri;
        var redirects = 0;
        try
        {
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                if (!string.IsNullOrEmpty(accept)) request.Headers.Accept.ParseAdd(accept);
                var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                // S4: headers or redirect hops that keep returning bytes must not trip the idle timer.
                timeout.ResetIdle();
                var status = (int)response.StatusCode;
                if (status is not (301 or 302 or 303 or 307 or 308)) return response;
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null) throw new InvalidDataException("Jackett returned a redirect without a location.");
                if (++redirects > MaxRedirects) throw new InvalidDataException("Jackett redirected too many times.");
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!IsSameOrigin(initialUri, next)) throw new InvalidDataException("Jackett redirected to a different server.");
                current = next;
            }
        }
        catch (HttpRequestException error) when (error.StatusCode is null)
        {
            throw new HttpRequestException(DescribeTransportError(error), error);
        }
    }

    private static string DescribeTransportError(HttpRequestException error)
    {
        if (error.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase))
            return "TLS error — could not establish a secure connection to the server.";
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
                return "TLS error — could not establish a secure connection to the server.";
            if (current is SocketException socket)
            {
                return socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain
                    ? "Host unreachable — the server address could not be resolved."
                    : "Host unreachable — could not connect to the server.";
            }
        }
        return "Host unreachable — could not connect to the server.";
    }

    private static bool IsSameOrigin(Uri first, Uri second) =>
        string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(first.Host, second.Host, StringComparison.OrdinalIgnoreCase)
        && first.Port == second.Port;

    private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, HttpTimeoutPolicy timeout, int maximumBytes, string tooLargeMessage)
    {
        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength.HasValue && declaredLength.Value > maximumBytes) throw new InvalidDataException(tooLargeMessage);
        timeout.ResetIdle();
        await using var raw = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var stream = timeout.WrapStream(raw);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (true)
        {
            var count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (buffer.Length + count > maximumBytes) throw new InvalidDataException(tooLargeMessage);
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private static bool LooksLikeTorrentFile(byte[] data) =>
        data.Length >= 2 && data[0] == (byte)'d' && data[^1] == (byte)'e'
        && data.AsSpan().IndexOf("4:info"u8) >= 0;

    private static string DecodeBody(byte[] data) => Encoding.UTF8.GetString(data);

    private static void ThrowIfHtml(HttpResponseMessage response, byte[] data, string expected)
    {
        var text = DecodeBody(data);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var htmlContentType = mediaType is not null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        var htmlBody = trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<body", StringComparison.OrdinalIgnoreCase);
        if (!htmlContentType && !htmlBody) return;
        throw new InvalidDataException(DescribeHtmlResponse(text, expected));
    }

    private static string DescribeHtmlResponse(string text, string expected)
    {
        if (text.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase)
            || text.Contains("just a moment", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cf-chl", StringComparison.OrdinalIgnoreCase))
            return $"Invalid API response — the server returned a Cloudflare challenge page instead of {expected}.";
        return $"Invalid API response — the server returned an HTML page instead of {expected}.";
    }

    private static void EnsureTorznabCaps(byte[] data, string? apiKey)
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
            throw new InvalidDataException("Invalid API response — the server did not return valid Torznab caps XML.", error);
        }
        if (document.Root is null) throw new InvalidDataException("Invalid API response — the server returned empty Torznab caps XML.");
        if (document.Root.Name.LocalName.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            var description = (string?)document.Root.Attribute("description") ?? "Jackett returned an error.";
            throw new InvalidDataException(MapServerError(SanitizeServerMessage(WebUtility.HtmlDecode(description), apiKey)));
        }
        if (!document.Root.Name.LocalName.Equals("caps", StringComparison.OrdinalIgnoreCase) || !document.Root.HasElements)
            throw new InvalidDataException("Invalid API response — the server returned XML that is not Torznab caps.");
    }

    private static IReadOnlyList<TorrentSearchResult> ParseJackettXml(byte[] data, string? apiKey)
    {
        try { return TorrentSearchResponseParser.ParseJackettXml(data); }
        catch (InvalidDataException error)
        {
            // Drop the inner exception: server-supplied error text may contain the key.
            throw new InvalidDataException(MapServerError(SanitizeServerMessage(error.Message, apiKey)));
        }
    }

    private static IReadOnlyList<TorrentSearchResult> ParseJackettJson(byte[] data, string? apiKey)
    {
        try { return TorrentSearchResponseParser.ParseJackettJson(data); }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException(MapServerError(SanitizeServerMessage(error.Message, apiKey)));
        }
    }

    private static TorrentSearchResult[] Order(IEnumerable<TorrentSearchResult> results) =>
        results.OrderByDescending(result => result.Seeders).ThenByDescending(result => result.PublishedAt ?? DateTimeOffset.MinValue).ToArray();

    private static void ValidateResponse(string? apiKey, byte[] data)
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
                throw new InvalidDataException(MapServerError(SanitizeServerMessage(WebUtility.HtmlDecode(error.Message), apiKey)));
            }
        }
    }

    private static string MapServerError(string message) =>
        message.Contains("Invalid API Key", StringComparison.OrdinalIgnoreCase)
            ? "Authentication required — the server rejected the API key."
            : message;

    // S4: server-supplied error text is shown in the UI; strip control/format chars,
    // cap length, and redact the API key (raw, URL-encoded, or in an apikey= query).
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
        message = string.Concat(message.Where(character =>
            !char.IsControl(character) && char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format)).Trim();
        if (message.Length > 300) message = message[..(char.IsHighSurrogate(message[299]) ? 299 : 300)];
        return message.Length == 0 ? "Jackett returned an error." : message;
    }

    private static void EnsureSuccess(HttpResponseMessage response, bool endpointsProbed = false)
    {
        if (!response.IsSuccessStatusCode) throw CreateHttpError(response.StatusCode, endpointsProbed);
    }

    private static HttpRequestException CreateHttpError(HttpStatusCode status, bool endpointsProbed)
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
        return new HttpRequestException(message, null, status);
    }
}
