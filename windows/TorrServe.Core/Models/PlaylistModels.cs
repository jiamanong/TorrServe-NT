using System;
using System.Text.Json.Serialization;

namespace TorrServe.Core.Models;

/// <summary>
/// PM-063: playlist launch mode. <see cref="Full"/> writes every playable
/// file from the start; <see cref="FromFurthestViewed"/> starts at the
/// furthest playable file TorrServer reports as viewed (falling back to the
/// start when the viewed state is unavailable).
/// </summary>
public enum PlaylistMode
{
    Full,
    FromFurthestViewed,
}

public sealed record PlaylistEntry(Uri Url, string Title);

public enum PlaylistBuildError
{
    NoEntries,
    InvalidUrl,
}

public sealed class PlaylistBuildException : Exception
{
    public PlaylistBuildException(PlaylistBuildError error, string message)
        : base(message)
    {
        Error = error;
    }

    public PlaylistBuildError Error { get; }
}

/// <summary>
/// MatriX /viewed entry (file_index starts at 1 and matches TorrentFile.Id).
/// </summary>
public sealed record TorrentViewedFile(
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("file_index")] int FileIndex,
    [property: JsonPropertyName("timecode")] double Timecode);
