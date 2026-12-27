using System.Text;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public static class TorrentSearchIdentity
{
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private static readonly string[] DefaultTrackers =
    [
        "udp://tracker.opentrackr.org:1337/announce",
        "udp://open.demonii.com:1337/announce",
        "udp://tracker.torrent.eu.org:451/announce"
    ];

    public static string? NormalizeHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim().ToLowerInvariant();
        if (value.Length == 40 && value.All(Uri.IsHexDigit) && value.Any(character => character != '0'))
            return value;
        if (value.Length != 32) return null;

        uint buffer = 0;
        var bits = 0;
        var bytes = new List<byte>(20);
        foreach (var character in value)
        {
            var digit = Base32Alphabet.IndexOf(character);
            if (digit < 0) return null;
            buffer = (buffer << 5) | (uint)digit;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)((buffer >> bits) & 0xff));
                buffer &= (1u << bits) - 1;
            }
        }
        if (bytes.Count != 20 || bytes.All(value => value == 0)) return null;
        return Convert.ToHexString(bytes.ToArray()).ToLowerInvariant();
    }

    public static string? HashFromMagnet(Uri? magnet)
    {
        if (magnet is null || !string.Equals(magnet.Scheme, "magnet", StringComparison.OrdinalIgnoreCase)) return null;
        var query = magnet.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var item in query)
        {
            var pair = item.Split('=', 2);
            if (!string.Equals(Uri.UnescapeDataString(pair[0].Replace('+', ' ')), "xt", StringComparison.OrdinalIgnoreCase)
                || pair.Length < 2) continue;
            var value = Uri.UnescapeDataString(pair[1].Replace('+', ' '));
            const string prefix = "urn:btih:";
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return NormalizeHash(value[prefix.Length..]);
        }
        return null;
    }

    public static Uri? Magnet(string hash, string title)
    {
        var normalized = NormalizeHash(hash);
        if (normalized is null) return null;
        var query = new List<KeyValuePair<string, string?>>
        {
            new("xt", $"urn:btih:{normalized}"), new("dn", title)
        };
        query.AddRange(DefaultTrackers.Select(tracker => new KeyValuePair<string, string?>("tr", tracker)));
        var encoded = string.Join('&', query.Select(item =>
            $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value ?? "")}"));
        return new Uri($"magnet:?{encoded}", UriKind.Absolute);
    }

    public static IReadOnlyList<TorrentSearchResult> Merge(IEnumerable<TorrentSearchResult> source)
    {
        var merged = new List<TorrentSearchResult>();
        var indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in source)
        {
            var hash = HashFromMagnet(result.MagnetUrl) ?? NormalizeHash(result.InfoHash);
            var key = hash is not null ? $"btih:{hash}" : result.BestDownloadUrl?.AbsoluteUri ?? result.Id;
            if (!indexes.TryGetValue(key, out var index))
            {
                indexes[key] = merged.Count;
                merged.Add(hash is null ? result : result with { Id = key });
                continue;
            }

            var old = merged[index];
            var best = result.Seeders > old.Seeders ? result : old;
            var other = result.Seeders > old.Seeders ? old : result;
            var trackers = string.Join(", ", (old.Tracker + ", " + result.Tracker)
                .Split(", ", StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            merged[index] = old with
            {
                Title = best.Title,
                Summary = string.IsNullOrEmpty(best.Summary) ? other.Summary : best.Summary,
                Tracker = trackers,
                DownloadUrl = best.DownloadUrl ?? other.DownloadUrl,
                MagnetUrl = best.MagnetUrl ?? other.MagnetUrl,
                PosterUrl = best.PosterUrl ?? other.PosterUrl,
                DetailsUrl = best.DetailsUrl ?? other.DetailsUrl,
                Size = best.Size > 0 ? best.Size : other.Size,
                Seeders = Math.Max(old.Seeders, result.Seeders),
                Peers = Math.Max(old.Peers, result.Peers),
                Categories = old.Categories.Concat(result.Categories).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                PublishedAt = best.PublishedAt ?? other.PublishedAt,
                InfoHash = hash ?? best.InfoHash,
                Year = string.IsNullOrEmpty(best.Year) ? other.Year : best.Year
            };
        }
        return merged;
    }

    /// <summary>
    /// Single source of truth for the per-row identity that the Search page
    /// stores in <c>SearchViewModel.AddedRowIDs</c> and that the row template
    /// gates the "Added" affordance on. Mirrors Swift's
    /// <c>result.id = "btih:&lt;normalized-hash&gt;"</c>
    /// (Sources/Features/Search/Parsing/TorrentSearchResponseParser.swift:103)
    /// by always preferring the server-returned hash, then a normalized hash
    /// extracted from the magnet URL, then the raw magnet URL as a last resort.
    ///
    /// Use this from every site that previously hand-rolled the 3-way ternary,
    /// so Add / MarkRowAdded / SearchAsync all agree on what counts as "the
    /// same row".
    /// </summary>
    public static string RowKey(string? torrentHash, string? magnetUrl)
    {
        if (!string.IsNullOrEmpty(torrentHash)) return torrentHash;
        if (!string.IsNullOrEmpty(magnetUrl) && Uri.TryCreate(magnetUrl, UriKind.Absolute, out var uri))
            return HashFromMagnet(uri) ?? magnetUrl;
        return magnetUrl ?? string.Empty;
    }
}
