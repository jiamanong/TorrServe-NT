using System.Net;
using System.Text;
using System.Text.Json;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public sealed class TorrentSearchClient(HttpClient httpClient) : ITorrentSearchClient
{
    private const int MaximumResponseBytes = 5_000_000;
    private const string UserAgent = "TorrServeSilicon/2.8 (Windows; native torrent search)";

    public async Task<IReadOnlyList<TorrentSearchResult>> SearchAsync(string query, TorrentSearchProvider provider, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(query, provider);
        // Swift parity: URLSessionConfiguration.timeoutIntervalForRequest = 15s (idle,
        // reset on every read), timeoutIntervalForResource = 25s (overall deadline).
        using var timeout = HttpTimeoutPolicy.Start(
            httpClient,
            TimeSpan.FromSeconds(15),
            TimeSpan.FromSeconds(25),
            cancellationToken);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Search source returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes) throw new InvalidDataException("Search source returned too much data.");
        // Headers just arrived; reset idle so the body-read phase starts a fresh window.
        timeout.ResetIdle();
        await using var rawStream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var stream = timeout.WrapStream(rawStream);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (true)
        {
            var count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (buffer.Length + count > MaximumResponseBytes) throw new InvalidDataException("Search source returned too much data.");
            buffer.Write(chunk, 0, count);
        }
        return TorrentSearchResponseParser.Parse(buffer.ToArray(), provider, response.RequestMessage?.RequestUri ?? request.RequestUri!);
    }

    public static HttpRequestMessage CreateRequest(string query, TorrentSearchProvider provider)
    {
        query = query.Trim();
        if (query.Length is 0 or > 500) throw new ArgumentException("Enter a search query of 1-500 characters.", nameof(query));
        var (uri, body) = provider switch
        {
            TorrentSearchProvider.Knaben => (new Uri("https://api.knaben.org/v1"), JsonSerializer.SerializeToUtf8Bytes(new { query, size = 300, order_by = "seeders", order_direction = "desc", hide_unsafe = true, hide_xxx = true })),
            TorrentSearchProvider.TorrentsCsv => (new Uri("https://torrents-csv.com/service/search?q=" + Uri.EscapeDataString(query)), null),
            TorrentSearchProvider.Yts => (new Uri("https://movies-api.accel.li/api/v2/list_movies.json?query_term=" + Uri.EscapeDataString(query) + "&limit=50&sort_by=seeds&order_by=desc"), null),
            TorrentSearchProvider.Nyaa => (new Uri("https://nyaa.si/?q=" + Uri.EscapeDataString(query) + "&f=0&c=0_0&s=seeders&o=desc"), null),
            TorrentSearchProvider.Rutor => (new Uri("https://rutor.info/search/0/0/010/2/" + Uri.EscapeDataString(query)), null),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/html;q=0.9");
        request.Content = body is null ? null : new ByteArrayContent(body);
        if (request.Content is not null) request.Content.Headers.ContentType = new("application/json");
        return request;
    }
}
