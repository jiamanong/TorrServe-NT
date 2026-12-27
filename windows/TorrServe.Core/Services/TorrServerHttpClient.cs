using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public sealed class TorrServerHttpClient : ITorrServerClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    // TorrServer renders these counters as
    // "BytesReadData: (torrent.Count) 972668318,". The Go type in the
    // parentheses is matched loosely ([^)]*) like the Swift
    // TorrServerSpeedMonitor.extractCounter pattern.
    private static readonly Regex ReadDataBytesRegex =
        new(@"BytesReadData:\s*\([^)]*\)\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex ReadUsefulDataBytesRegex =
        new(@"BytesReadUsefulData:\s*\([^)]*\)\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex ReadBytesRegex =
        new(@"BytesRead:\s*\([^)]*\)\s*(\d+)", RegexOptions.Compiled);

    private static readonly TimeSpan JsonTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PreloadTimeout = TimeSpan.FromSeconds(60);

    public TorrServerHttpClient(HttpClient httpClient, Uri? baseUri = null)
    {
        _httpClient = httpClient;
        _baseUri = EnsureTrailingSlash(baseUri ?? httpClient.BaseAddress ?? new Uri("http://127.0.0.1:8090/"));
    }

    public async Task<IReadOnlyList<NativeTorrent>> ListTorrentsAsync(CancellationToken cancellationToken = default)
    {
        var json = await PostTorrentsAsync(new { action = "list" }, cancellationToken);
        return JsonSerializer.Deserialize<List<NativeTorrent>>(json, _jsonOptions) ?? [];
    }

    public async Task<NativeTorrent> GetTorrentAsync(string hash, CancellationToken cancellationToken = default)
    {
        var json = await PostTorrentsAsync(new { action = "get", hash }, cancellationToken);
        return JsonSerializer.Deserialize<NativeTorrent>(json, _jsonOptions)
            ?? throw new InvalidDataException("TorrServer returned an empty torrent response.");
    }

    public async Task<NativeTorrent> AddMagnetAsync(
        string magnet, string title = "", string poster = "", string category = "",
        CancellationToken cancellationToken = default)
    {
        var json = await PostTorrentsAsync(new
        {
            action = "add", link = magnet, title, poster, category, save_to_db = true
        }, cancellationToken);
        return JsonSerializer.Deserialize<NativeTorrent>(json, _jsonOptions)
            ?? throw new InvalidDataException("TorrServer returned an empty torrent response.");
    }

    public async Task RemoveTorrentAsync(string hash, CancellationToken cancellationToken = default)
        => _ = await PostTorrentsAsync(new { action = "rem", hash }, cancellationToken);

    public async Task DropTorrentCacheAsync(string hash, CancellationToken cancellationToken = default)
        => _ = await PostTorrentsAsync(new { action = "drop", hash }, cancellationToken);

    public async Task<TorrServerCacheState> GetCacheStateAsync(string hash, CancellationToken cancellationToken = default)
    {
        using var response = await PostAsync("cache", new { action = "get", hash }, TimeSpan.FromSeconds(8), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TorrServerCacheState>(_jsonOptions, cancellationToken)
            ?? throw new InvalidDataException("TorrServer returned an empty cache response.");
    }

    public async Task<TorrServerSettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await PostAsync("settings", new { action = "get" }, JsonTimeout, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return TorrServerSettingsSnapshot.Parse(bytes);
    }

    public async Task UpdateSettingsAsync(
        TorrServerSettingsSnapshot current, TorrServerSettingsDraft draft,
        CancellationToken cancellationToken = default)
    {
        using var settings = JsonDocument.Parse(current.SerializeWith(draft));
        using var response = await PostAsync("settings", new { action = "set", sets = settings.RootElement }, JsonTimeout, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<IReadOnlyList<NativeTorrent>> UploadTorrentAsync(
        Stream torrent, string fileName, string title = "", string poster = "", string category = "",
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("true"), "save");
        if (!string.IsNullOrEmpty(title)) form.Add(new StringContent(title), "title");
        if (!string.IsNullOrEmpty(poster)) form.Add(new StringContent(poster), "poster");
        if (!string.IsNullOrEmpty(category)) form.Add(new StringContent(category), "category");
        var fileContent = new StreamContent(torrent);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-bittorrent");
        form.Add(fileContent, "file", Path.GetFileName(fileName));

        using var timeout = HttpTimeoutPolicy.Start(
            _httpClient,
            idleTimeout: UploadTimeout,
            resourceTimeout: Timeout.InfiniteTimeSpan,
            userToken: cancellationToken);
        using var response = await _httpClient.PostAsync(new Uri(_baseUri, "torrent/upload"), form, timeout.Token);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        if (document.RootElement.ValueKind == JsonValueKind.Array)
            return document.RootElement.Deserialize<List<NativeTorrent>>(_jsonOptions) ?? [];
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            var single = document.RootElement.Deserialize<NativeTorrent>(_jsonOptions);
            return single is null ? [] : [single];
        }
        return [];
    }

    public async Task UpdateMetadataAsync(
        string hash, string title, string poster, string category,
        CancellationToken cancellationToken = default)
        => _ = await PostTorrentsAsync(new { action = "set", hash, title, poster, category }, cancellationToken);

    public Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file)
    {
        var uri = new Uri(_baseUri, $"stream/{Uri.EscapeDataString(file.DisplayName)}");
        var builder = new UriBuilder(uri)
        {
            Query = $"link={Uri.EscapeDataString(torrent.Hash)}&index={file.Id}&play="
        };
        return builder.Uri;
    }

    /// <summary>
    /// W06.2: open the <c>/stream/</c> response as a Stream. Caller owns
    /// disposal. The underlying HttpClient.Timeout is left at the
    /// composition-time value (infinite per AppServices) so long
    /// downloads are not killed mid-stream. Throws
    /// <see cref="HttpRequestException"/> on non-2xx (GetStreamAsync
    /// surfaces the inner response status).
    /// </summary>
    public async Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default)
    {
        var uri = GetStreamUri(torrent, file)
            ?? throw new InvalidOperationException("Failed to build stream URI for the selected file.");
        return await _httpClient.GetStreamAsync(uri, cancellationToken).ConfigureAwait(false);
    }

    public async Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default)
    {
        var uri = new UriBuilder(new Uri(_baseUri, "stream"))
        {
            Query = $"link={Uri.EscapeDataString(torrentHash)}&index={fileId}&preload="
        }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var timeout = HttpTimeoutPolicy.Start(
            _httpClient,
            idleTimeout: PreloadTimeout,
            resourceTimeout: Timeout.InfiniteTimeSpan,
            userToken: cancellationToken);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        // Swift parity: URLSession idle timeout = 3s for the /echo health probe.
        using var timeout = HttpTimeoutPolicy.Start(
            _httpClient,
            idleTimeout: TimeSpan.FromSeconds(3),
            resourceTimeout: Timeout.InfiniteTimeSpan,
            userToken: cancellationToken);
        using var response = await _httpClient.GetAsync(new Uri(_baseUri, "echo"), timeout.Token);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>
    /// Swift parity: <c>TorrServerSpeedMonitor.fetchStat</c> issues GET
    /// <c>/stat</c> with a 1.5 s request timeout and parses the
    /// <c>BytesReadData</c> counter. The body is plain text, so this
    /// endpoint is not part of the JSON <c>/torrents</c> surface.
    /// </summary>
    public async Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = HttpTimeoutPolicy.Start(
            _httpClient,
            idleTimeout: TimeSpan.FromSeconds(1.5),
            resourceTimeout: Timeout.InfiniteTimeSpan,
            userToken: cancellationToken);
        using var response = await _httpClient.GetAsync(new Uri(_baseUri, "stat"), timeout.Token);
        await EnsureSuccessAsync(response, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseReadDataBytes(text);
    }

    /// <summary>
    /// Extracts the cumulative received-bytes counter from a <c>/stat</c>
    /// body, preferring <c>BytesReadData</c> exactly like the Swift
    /// extractor's fallback chain. Returns <c>null</c> when TorrServer
    /// does not expose any of the counters.
    /// </summary>
    internal static long? ParseReadDataBytes(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return MatchCounter(ReadDataBytesRegex, text)
            ?? MatchCounter(ReadUsefulDataBytesRegex, text)
            ?? MatchCounter(ReadBytesRegex, text);
    }

    private static long? MatchCounter(Regex pattern, string text)
    {
        var match = pattern.Match(text);
        return match.Success && long.TryParse(match.Groups[1].Value, out var value)
            ? value
            : null;
    }

    private async Task<string> PostTorrentsAsync(object body, CancellationToken cancellationToken)
    {
        using var response = await PostAsync("torrents", body, JsonTimeout, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async Task<HttpResponseMessage> PostAsync(
        string path, object body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, path))
        {
            Content = JsonContent.Create(body, options: _jsonOptions)
        };
        using var timeoutPolicy = HttpTimeoutPolicy.Start(
            _httpClient,
            idleTimeout: timeout,
            resourceTimeout: Timeout.InfiniteTimeSpan,
            userToken: cancellationToken);
        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutPolicy.Token);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
        if (body.Length == 0)
            body = $"TorrServer returned HTTP {(int)response.StatusCode} ({response.StatusCode}).";
        throw new HttpRequestException(body, null, response.StatusCode);
    }

    private static Uri EnsureTrailingSlash(Uri uri)
        => uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
}
