using System;
using System.Collections.Generic;
using System.Text;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services.Playlists;

/// <summary>
/// PM-063: builds an extended M3U (#EXTM3U / #EXTINF:-1,title) playlist from
/// already-resolved entries. Pure text generation - no file system, UI or
/// player dependency, so the ordering/encoding/URL rules are unit-testable.
/// </summary>
public static class PlaylistBuilder
{
    public const string Header = "#EXTM3U";

    public static string Build(IReadOnlyList<PlaylistEntry> entries)
    {
        if (entries is null || entries.Count == 0)
        {
            throw new PlaylistBuildException(PlaylistBuildError.NoEntries, "Playlist has no entries.");
        }

        var builder = new StringBuilder();
        builder.Append(Header).Append('\n');
        foreach (var entry in entries)
        {
            if (entry is null || !IsSafePlaylistUrl(entry.Url))
            {
                throw new PlaylistBuildException(
                    PlaylistBuildError.InvalidUrl,
                    "Playlist URL must be an absolute http/https URL without credentials.");
            }

            builder.Append("#EXTINF:-1,").Append(SanitizeTitle(entry.Title)).Append('\n');
            builder.Append(entry.Url.AbsoluteUri).Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>
    /// Only absolute http/https URLs with a host and no userinfo are written.
    /// Control characters are rejected too so a URL cannot break the line
    /// structure of the playlist.
    /// </summary>
    public static bool IsSafePlaylistUrl(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (string.IsNullOrEmpty(uri.Host)) return false;
        foreach (var ch in uri.AbsoluteUri)
        {
            if (IsLineBreaking(ch)) return false;
        }
        return true;
    }

    /// <summary>
    /// Strips CR/LF and every other control character from a title so a
    /// title cannot inject extra #EXTINF or URL lines.
    /// </summary>
    public static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrEmpty(title)) return string.Empty;
        var builder = new StringBuilder(title.Length);
        foreach (var ch in title)
        {
            if (IsLineBreaking(ch)) continue;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    private static bool IsLineBreaking(char ch)
        => char.IsControl(ch) || ch == '\u2028' || ch == '\u2029';

    /// <summary>
    /// From Furthest Viewed start position: the last playable file (in torrent
    /// order) whose id is reported as viewed. Returns 0 when nothing matches,
    /// which is the documented safe fallback to the beginning.
    /// </summary>
    public static int ResolveStartIndex(IReadOnlyList<int> playableFileIds, IReadOnlySet<int> viewedFileIds)
    {
        if (playableFileIds is null || playableFileIds.Count == 0
            || viewedFileIds is null || viewedFileIds.Count == 0)
        {
            return 0;
        }

        var furthest = 0;
        for (var i = 0; i < playableFileIds.Count; i++)
        {
            if (viewedFileIds.Contains(playableFileIds[i])) furthest = i;
        }
        return furthest;
    }
}
