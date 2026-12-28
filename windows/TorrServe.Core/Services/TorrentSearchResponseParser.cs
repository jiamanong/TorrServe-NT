using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using HtmlAgilityPack;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public static class TorrentSearchResponseParser
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Uri Knaben = new("https://knaben.org");
    private static readonly Uri Csv = new("https://torrents-csv.com");
    private static readonly Uri Rutor = new("https://rutor.info");
    private static readonly Uri Nyaa = new("https://nyaa.si");
    private static readonly Uri Yts = new("https://yts.bz");

    public static IReadOnlyList<TorrentSearchResult> Parse(byte[] data, TorrentSearchProvider provider, Uri pageUri) =>
        provider is TorrentSearchProvider.Rutor or TorrentSearchProvider.Nyaa
            ? ParseHtml(data, provider, pageUri)
            : ParseJson(data, provider);

    public static IReadOnlyList<TorrentSearchResult> ParseJackettXml(byte[] data)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(data);
            using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreProcessingInstructions = true
            });
            document = XDocument.Load(reader, LoadOptions.None);
        }
        catch (Exception error) when (error is System.Xml.XmlException or InvalidOperationException)
        { throw new InvalidDataException("Invalid API response — the server returned invalid Jackett XML.", error); }

        var errorNode = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "error");
        if (errorNode is not null) throw new InvalidDataException((string?)errorNode.Attribute("description") ?? "Jackett returned an error.");
        return document.Descendants().Where(element => element.Name.LocalName == "item").Select(ParseJackettItem).ToArray();
    }

    /// <summary>
    /// Parses the Jackett-compatible JSON results API ({"Results":[...]}). Used
    /// when the Torznab endpoint is unavailable or protected by a different
    /// authentication policy. Field matching is case-insensitive and tolerant of
    /// string or number values because compatible providers serialize some fields
    /// differently.
    /// </summary>
    public static IReadOnlyList<TorrentSearchResult> ParseJackettJson(byte[] data)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(data); }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid API response — the server returned invalid Jackett JSON.", error);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid API response — the server returned JSON that is not a Jackett results object.");
            if (TryGetJsonProperty(root, "error", out var errorValue)
                && errorValue.ValueKind is JsonValueKind.String or JsonValueKind.Object)
            {
                var message = errorValue.ValueKind == JsonValueKind.String
                    ? errorValue.GetString() ?? string.Empty
                    : JsonPropertyText(errorValue, "message", "Message", "description", "Description");
                if (message.Trim().Length > 0) throw new InvalidDataException(message.Trim());
            }
            if (!TryGetJsonProperty(root, "Results", out var resultsValue) || resultsValue.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid API response — the server returned JSON without a Jackett Results array.");
            var results = new List<TorrentSearchResult>();
            foreach (var item in resultsValue.EnumerateArray())
            {
                var parsed = ParseJackettJsonItem(item);
                if (parsed is not null) results.Add(parsed);
            }
            return results;
        }
    }

    private static TorrentSearchResult? ParseJackettJsonItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var guid = JsonPropertyText(item, "Guid", "guid");
        var title = JsonPropertyText(item, "Title", "title").Trim();
        if (title.Length == 0) title = "Torrent";
        var magnet = SafeUri(JsonPropertyText(item, "MagnetUri", "magnetUri", "MagnetUrl", "magnetUrl"));
        var link = SafeWebUri(JsonPropertyText(item, "Link", "link", "DownloadUrl", "downloadUrl"));
        var details = SafeWebUri(JsonPropertyText(item, "InfoUrl", "infoUrl", "Details", "details"));
        if (details is null) details = SafeWebUri(guid);
        var poster = SafeWebUri(JsonPropertyText(item, "Poster", "poster", "PosterUrl", "posterUrl"));
        var infoHash = JsonPropertyText(item, "InfoHash", "infoHash");
        if (infoHash.Length == 0) infoHash = TorrentSearchIdentity.HashFromMagnet(magnet) ?? string.Empty;
        var tracker = JsonPropertyText(item, "Tracker", "tracker", "TrackerId", "trackerId");
        if (tracker.Length == 0) tracker = "Jackett";
        var summary = PlainText(JsonPropertyText(item, "Description", "description"));
        var pubDate = ParseDate(JsonPropertyText(item, "PublishDate", "publishDate", "FirstSeen", "firstSeen"));
        var size = ParseLong(JsonPropertyText(item, "Size", "size"));
        var seeders = ParseLong(JsonPropertyText(item, "Seeders", "seeders"));
        var peers = ParseLong(JsonPropertyText(item, "Peers", "peers"));
        var year = JsonPropertyText(item, "Year", "year");
        if (year.Length == 0 && TryGetJsonProperty(item, "info", out var info) && info.ValueKind == JsonValueKind.Object)
            year = JsonPropertyText(info, "relased", "released", "year");
        var categories = ParseJackettJsonCategories(item);
        var id = guid.Length > 0 ? guid : infoHash.Length > 0 ? infoHash : magnet?.AbsoluteUri ?? link?.AbsoluteUri ?? title;
        return new TorrentSearchResult(id, title, summary, tracker, link, magnet, poster, details,
            Math.Max(0, size), ClampInt(seeders), ClampInt(peers), categories, pubDate, infoHash, year);
    }

    private static IReadOnlyList<string> ParseJackettJsonCategories(JsonElement item)
    {
        var categories = new List<string>();
        if (TryGetJsonProperty(item, "Category", out var category))
        {
            if (category.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in category.EnumerateArray())
                {
                    switch (entry.ValueKind)
                    {
                        case JsonValueKind.Number:
                            categories.Add(entry.GetRawText());
                            break;
                        case JsonValueKind.String:
                            var text = entry.GetString()?.Trim() ?? string.Empty;
                            if (text.Length > 0) categories.Add(text);
                            break;
                        case JsonValueKind.Object:
                            var id = JsonPropertyText(entry, "ID", "Id", "id");
                            if (id.Length > 0) categories.Add(id);
                            else
                            {
                                var name = JsonPropertyText(entry, "Name", "name");
                                if (name.Length > 0) categories.Add(name);
                            }
                            break;
                    }
                }
            }
            else if (category.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                var text = category.ValueKind == JsonValueKind.Number ? category.GetRawText() : category.GetString()?.Trim() ?? string.Empty;
                if (text.Length > 0) categories.Add(text);
            }
        }
        var description = JsonPropertyText(item, "CategoryDesc", "categoryDesc");
        if (description.Length > 0)
        {
            categories.Add(description);
            if (description.StartsWith("Movie", StringComparison.OrdinalIgnoreCase)) categories.Add("2000");
            else if (description.StartsWith("TV", StringComparison.OrdinalIgnoreCase)) categories.Add("5000");
        }
        return categories.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool TryGetJsonProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string JsonPropertyText(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetJsonProperty(element, name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? string.Empty;
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        }
        return string.Empty;
    }

    private static TorrentSearchResult ParseJackettItem(XElement item)
    {
        string Value(string name) => item.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value.Trim() ?? "";
        var attrs = item.Descendants().Where(x => x.Name.LocalName == "attr")
            .Select(x => new KeyValuePair<string, string>((string?)x.Attribute("name") ?? "", (string?)x.Attribute("value") ?? ""))
            .Where(x => x.Key.Length > 0).GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.Select(pair => pair.Value).ToArray(), StringComparer.OrdinalIgnoreCase);
        string Attr(string name) => attrs.TryGetValue(name, out var values) ? values.LastOrDefault() ?? "" : "";
        var enclosure = item.Elements().FirstOrDefault(x => x.Name.LocalName == "enclosure");
        var link = (string?)enclosure?.Attribute("url");
        if (string.IsNullOrWhiteSpace(link)) link = Value("link");
        var linkUri = SafeUri(link);
        var magnet = SafeUri(Attr("magneturl"));
        Uri? download = linkUri;
        if (linkUri?.Scheme.Equals("magnet", StringComparison.OrdinalIgnoreCase) == true) { magnet ??= linkUri; download = null; }
        var guid = Value("guid");
        var infoHash = Attr("infohash");
        var title = Value("title");
        var categories = item.Elements().Where(x => x.Name.LocalName == "category").Select(x => x.Value.Trim())
            .Concat(attrs.TryGetValue("category", out var cats) ? cats : []).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var pubDate = ParseDate(Value("pubDate"));
        var size = ParseLong(Value("size"));
        if (size <= 0) size = ParseLong((string?)enclosure?.Attribute("length"));
        return new TorrentSearchResult(guid.Length > 0 ? guid : infoHash.Length > 0 ? infoHash : Value("link"), title.Length > 0 ? title : "Torrent",
            PlainText(Value("description")), Value("jackettindexer"), download, magnet, SafeWebUri(Attr("coverurl")), SafeWebUri(Value("comments")),
            Math.Max(0, size), ClampInt(ParseLong(Attr("seeders"))), ClampInt(ParseLong(Attr("peers"))), categories, pubDate, infoHash, Attr("year"));
    }

    private static IReadOnlyList<TorrentSearchResult> ParseJson(byte[] data, TorrentSearchProvider provider)
    {
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        switch (provider)
        {
            case TorrentSearchProvider.Knaben:
                if (!root.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array) throw InvalidResponse();
                return hits.EnumerateArray().Select(item =>
                {
                    var categories = Strings(item, "categoryId").Select(ParseLong).ToArray();
                    var category = categories.Any(value => value is >= 2_000_000 and < 3_000_000) ? new[] { "5000" }
                        : categories.Any(value => value is >= 3_000_000 and < 4_000_000) ? new[] { "2000" } : [];
                    return Make(provider, Text(item, "title"), Text(item, "hash"), SafeUri(Text(item, "magnetUrl")), Long(item, "bytes"), Long(item, "seeders"), Long(item, "peers"), ParseDate(Text(item, "date")), category,
                        SafeWebUri(Text(item, "details")), summary: Text(item, "description"));
                }).Where(x => x is not null).Cast<TorrentSearchResult>().ToArray();
            case TorrentSearchProvider.TorrentsCsv:
                if (!root.TryGetProperty("torrents", out var torrents) || torrents.ValueKind != JsonValueKind.Array) throw InvalidResponse();
                return torrents.EnumerateArray().Select(item => Make(provider, Text(item, "name"), Text(item, "infohash"), null, Long(item, "size_bytes"), Long(item, "seeders"), Long(item, "leechers"), Epoch(Text(item, "created_unix"))))
                    .Where(x => x is not null).Cast<TorrentSearchResult>().ToArray();
            case TorrentSearchProvider.Yts:
                if (Text(root, "status") != "ok" || !root.TryGetProperty("data", out var body)) throw InvalidResponse();
                if (Long(body, "movie_count") == 0 && !body.TryGetProperty("movies", out _)) return [];
                if (!body.TryGetProperty("movies", out var movies) || movies.ValueKind != JsonValueKind.Array) throw InvalidResponse();
                return movies.EnumerateArray().SelectMany(movie =>
                {
                    var title = Text(movie, "title_long"); if (title.Length == 0) title = Text(movie, "title");
                    if (!movie.TryGetProperty("torrents", out var list) || list.ValueKind != JsonValueKind.Array) return [];
                    return list.EnumerateArray().Select(torrent =>
                    {
                        var format = string.Join(" ", new[] { "quality", "type", "video_codec" }.Select(key => Text(torrent, key)).Where(x => x.Length > 0).Select(x => $"[{x}]"));
                        return Make(provider, title + (format.Length > 0 ? " " + format : ""), Text(torrent, "hash"), null, Long(torrent, "size_bytes"), Long(torrent, "seeds"), Long(torrent, "peers"), Epoch(Text(torrent, "date_uploaded_unix")), ["2000"], SafeWebUri(Text(movie, "url")), SafeWebUri(Text(movie, "medium_cover_image")), Text(movie, "summary"), Text(movie, "year"));
                    }).Where(x => x is not null).Cast<TorrentSearchResult>();
                }).ToArray();
            default: throw InvalidResponse();
        }
    }

    private static IReadOnlyList<TorrentSearchResult> ParseHtml(byte[] data, TorrentSearchProvider provider, Uri pageUri)
    {
        var html = new HtmlDocument { OptionAutoCloseOnEnd = true, OptionFixNestedTags = true, OptionReadEncoding = false };
        html.LoadHtml(new UTF8Encoding(false, false).GetString(data));
        string tableXPath = provider == TorrentSearchProvider.Rutor ? "//div[@id='index']//table" : "//table[contains(concat(' ', normalize-space(@class), ' '), ' torrent-list ')]";
        if (html.DocumentNode.SelectNodes(tableXPath) is not { Count: > 0 })
        {
            var text = WebUtility.HtmlDecode(html.DocumentNode.InnerText).ToLowerInvariant();
            if (text.Contains("no results found") || text.Contains("ничего не найдено")) return [];
            throw InvalidResponse();
        }
        var rows = html.DocumentNode.SelectNodes(tableXPath + "//tr[td]") ?? new HtmlNodeCollection(null);
        var results = new List<TorrentSearchResult>();
        foreach (var row in rows)
        {
            var cells = row.SelectNodes("./td") ?? new HtmlNodeCollection(null);
            if (provider == TorrentSearchProvider.Rutor)
            {
                var titleNode = row.SelectNodes("./td[2]/a[contains(@href, '/torrent/')]")?.LastOrDefault();
                if (cells.Count < 4 || titleNode is null) continue;
                var magnet = SafeUri(row.SelectSingleNode(".//a[starts-with(@href, 'magnet:')]")?.GetAttributeValue("href", ""));
                var last = row.SelectSingleNode("./td[last()]");
                var spans = last?.SelectNodes("./span");
                results.AddIfValid(Make(provider, titleNode.InnerText, "", magnet, FileSize(cells[^2].InnerText), ParseLong(spans?.ElementAtOrDefault(0)?.InnerText), ParseLong(spans?.ElementAtOrDefault(2)?.InnerText), RussianDate(cells[0].InnerText), details: ResolveWeb(titleNode.GetAttributeValue("href", ""), pageUri)));
            }
            else
            {
                var titleNode = row.SelectNodes("./td[2]/a[not(contains(@class, 'comments'))]")?.LastOrDefault();
                if (cells.Count < 7 || titleNode is null) continue;
                var magnet = SafeUri(row.SelectSingleNode(".//a[starts-with(@href, 'magnet:')]")?.GetAttributeValue("href", ""));
                var published = cells[4].GetAttributeValue("data-timestamp", "");
                results.AddIfValid(Make(provider, titleNode.InnerText, "", magnet, FileSize(cells[3].InnerText), ParseLong(cells[5].InnerText), ParseLong(cells[6].InnerText), Epoch(published), ["5000"], ResolveWeb(titleNode.GetAttributeValue("href", ""), pageUri)));
            }
        }
        return results;
    }

    private static TorrentSearchResult? Make(TorrentSearchProvider provider, string title, string hash, Uri? magnet = null, long size = 0, long seeders = 0, long peers = 0,
        DateTimeOffset? date = null, IReadOnlyList<string>? categories = null, Uri? details = null, Uri? poster = null, string summary = "", string year = "")
    {
        title = WebUtility.HtmlDecode(title).Trim();
        hash = TorrentSearchIdentity.HashFromMagnet(magnet) ?? TorrentSearchIdentity.NormalizeHash(hash) ?? "";
        if (title.Length == 0 || hash.Length == 0) return null;
        magnet ??= TorrentSearchIdentity.Magnet(hash, title);
        if (magnet is null) return null;
        return new TorrentSearchResult("btih:" + hash, Clip(title, 2000), Clip(PlainText(summary), 20_000), ProviderName(provider), null, magnet, poster, details,
            Math.Max(0, size), ClampInt(seeders), ClampInt(peers), categories ?? [], date, hash, year);
    }

    public static long FileSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var match = System.Text.RegularExpressions.Regex.Match(value.Replace(',', '.').ToUpperInvariant(), @"([0-9]+(?:\.[0-9]+)?)\s*([KMGT]?I?B|[БКМГТ]Б)");
        if (!match.Success || !double.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var amount)) return 0;
        var power = match.Groups[2].Value[0] switch { 'K' or 'К' => 1, 'M' or 'М' => 2, 'G' or 'Г' => 3, 'T' or 'Т' => 4, _ => 0 };
        var bytes = amount * Math.Pow(1024, power);
        return double.IsFinite(bytes) && bytes >= 0 && bytes < long.MaxValue ? (long)bytes : 0;
    }

    private static string ProviderName(TorrentSearchProvider provider) => provider switch { TorrentSearchProvider.TorrentsCsv => "TorrentsCSV", _ => provider.ToString() };
    private static InvalidDataException InvalidResponse() => new("The source returned an unexpected response or a verification page. Try another source.");
    private static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ValueKind == JsonValueKind.Number ? value.ToString() : "" : "";
    private static long Long(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? ParseLong(value.ToString()) : 0;
    private static IEnumerable<string> Strings(JsonElement e, string name) => e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(x => x.ToString()) : [];
    private static long ParseLong(string? value) => long.TryParse((value ?? "").Replace(",", "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? Math.Max(0, number) : 0;
    private static int ClampInt(long value) => (int)Math.Clamp(value, 0, int.MaxValue);
    private static string Clip(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
    private static string PlainText(string value) => System.Text.RegularExpressions.Regex.Replace(WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(value, "<[^>]+>", " ")), @"\s+", " ").Trim();
    private static Uri? SafeUri(string? value) => Uri.TryCreate(WebUtility.HtmlDecode(value?.Trim()), UriKind.Absolute, out var uri) && (uri.Scheme == "magnet" ? TorrentSearchIdentity.HashFromMagnet(uri) is not null : uri.Scheme is "http" or "https") ? uri : null;
    private static Uri? SafeWebUri(string? value) => SafeUri(value) is { Scheme: "http" or "https" } uri ? uri : null;
    private static Uri? ResolveWeb(string? value, Uri baseUri) => Uri.TryCreate(baseUri, WebUtility.HtmlDecode(value?.Trim()), out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    private static DateTimeOffset? Epoch(string? value) => long.TryParse(value, out var seconds) && seconds > 0 && seconds < 32_503_680_000 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    private static DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    private static DateTimeOffset? RussianDate(string value)
    {
        var months = new[] { ("янв", "Jan"), ("фев", "Feb"), ("мар", "Mar"), ("апр", "Apr"), ("май", "May"), ("июн", "Jun"), ("июл", "Jul"), ("авг", "Aug"), ("сен", "Sep"), ("окт", "Oct"), ("ноя", "Nov"), ("дек", "Dec") };
        foreach (var (ru, en) in months) value = value.Replace(ru, en, StringComparison.OrdinalIgnoreCase);
        return DateTimeOffset.TryParseExact(value.Trim(), "dd MMM yy", CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }
}

internal static class TorrentResultListExtensions
{
    public static void AddIfValid(this List<TorrentSearchResult> results, TorrentSearchResult? result) { if (result is not null) results.Add(result); }
}
