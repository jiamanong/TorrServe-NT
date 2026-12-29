using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TorrServe.Core.Models;

// LIB-5: Swift-parity torrent state enumeration. Maps the TorrServer
// Stat integer (0..5) to a portable enum so the WinUI bindings can
// resolve a localized word via ResourceLoader and the row can colour
// itself independently of the StatString server copy. Mirrors
// LibraryPresentationSupport.swift:144-161.
public enum TorrentStatusKind
{
    Added,
    FetchingMetadata,
    Buffering,
    Streaming,
    Closed,
    Ready,
    Unknown,
}

public sealed record TorrentFile(int Id, string Path, long Length)
{
    private static readonly HashSet<string> PlayableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".webm", ".ts", ".m2ts",
        ".mpg", ".mpeg", ".flv", ".wmv", ".mp3", ".m4a", ".aac", ".flac",
        ".wav", ".ogg", ".opus"
    };

    public string StableId => $"{Id}:{Path}";
    public string DisplayName => System.IO.Path.GetFileName(Path.Replace('\\', '/'));
    public string FileExtension => System.IO.Path.GetExtension(DisplayName).ToLowerInvariant();
    public bool IsPlayable => PlayableExtensions.Contains(FileExtension);
    // W08 H12: pre-formatted byte count for the detail-pane files ListView.
    // Duplicated from windows/.../SearchResultRow.cs:131-141 (Ponytail: no shared utility).
    public string LengthString => FormatBytes(Length);

    private static string FormatBytes(long bytes)
    {
        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        const double GB = MB * 1024.0;
        if (bytes >= GB) return $"{bytes / GB:F2} GB";
        if (bytes >= MB) return $"{bytes / MB:F1} MB";
        if (bytes >= KB) return $"{bytes / KB:F1} KB";
        return $"{bytes} B";
    }
}

[JsonConverter(typeof(NativeTorrentJsonConverter))]
// LIB-5 rf1: the live fields are settable + INPC so the 2-s stats timer
// can refresh an existing row in place (no collection reset, no lost
// selection). Metadata fields stay init-only; the JSON converter is
// unchanged because object initializers accept `set`.
public sealed record NativeTorrent : INotifyPropertyChanged
{
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Poster { get; init; } = "";

    // W10.10: the poster the List row and the Posters card actually paint.
    // The inline Poster is what TorrServer returned for this torrent, which
    // is empty unless the server itself carries one; the cached metadata
    // poster (LibraryMetadata.PosterUrl) is the second source macOS reads
    // (metadata?.posterURL in LibraryCards.swift:241). LibraryViewModel
    // projects the winner here when it rebuilds / refreshes the rows, so
    // the row template never needs a VM call and an empty value keeps the
    // placeholder visible.
    private string _displayPoster = "";
    public string DisplayPoster
    {
        get => _displayPoster;
        set
        {
            if (_displayPoster == value) return;
            _displayPoster = value;
            Raise();
        }
    }

    // Library parity: "downloaded locally" badge for the List row and the
    // Posters card. Projected by LibraryViewModel from the offline cache
    // (completed record + on-disk file check) alongside DisplayPoster, so
    // no template getter touches the file system.
    private bool _isDownloaded;
    public bool IsDownloaded
    {
        get => _isDownloaded;
        set
        {
            if (_isDownloaded == value) return;
            _isDownloaded = value;
            Raise();
        }
    }

    // Library parity: poster card width, recomputed by the page from the
    // available width (Swift GridItem(.adaptive(minimum: 150))). The card
    // keeps the macOS 2:3 poster ratio, so the height follows the width.
    private double _posterCardWidth = 172;
    public double PosterCardWidth
    {
        get => _posterCardWidth;
        set
        {
            if (Math.Abs(_posterCardWidth - value) < 0.5) return;
            _posterCardWidth = value;
            Raise();
            Raise(nameof(PosterCardHeight));
        }
    }

    public double PosterCardHeight => Math.Round(PosterCardWidth * 1.5);

    public string? Data { get; init; }
    public long Timestamp { get; init; }
    public string? Name { get; init; }
    public string Hash { get; init; } = "";

    private int _stat;
    public int Stat
    {
        get => _stat;
        set
        {
            if (_stat == value) return;
            _stat = value;
            Raise();
            Raise(nameof(StatusKind));
            Raise(nameof(IsActive));
        }
    }

    private string _statString = "";
    public string StatString
    {
        get => _statString;
        set
        {
            if (_statString == value) return;
            _statString = value;
            Raise();
            Raise(nameof(SecondaryLine));
        }
    }

    private long _loadedSize;
    public long LoadedSize
    {
        get => _loadedSize;
        set
        {
            if (_loadedSize == value) return;
            _loadedSize = value;
            Raise();
            Raise(nameof(Progress));
            Raise(nameof(MenuBufferProgress));
        }
    }

    private long _torrentSize;
    public long TorrentSize
    {
        get => _torrentSize;
        set
        {
            if (_torrentSize == value) return;
            _torrentSize = value;
            Raise();
            Raise(nameof(Progress));
            Raise(nameof(MenuBufferProgress));
        }
    }

    private long _preloadedBytes;
    public long PreloadedBytes
    {
        get => _preloadedBytes;
        set
        {
            if (_preloadedBytes == value) return;
            _preloadedBytes = value;
            Raise();
            Raise(nameof(BufferingProgress));
        }
    }

    private long _preloadSize;
    public long PreloadSize
    {
        get => _preloadSize;
        set
        {
            if (_preloadSize == value) return;
            _preloadSize = value;
            Raise();
            Raise(nameof(BufferingProgress));
        }
    }

    private double _downloadSpeed;
    public double DownloadSpeed
    {
        get => _downloadSpeed;
        set
        {
            if (_downloadSpeed == value) return;
            _downloadSpeed = value;
            Raise();
            Raise(nameof(HasDownloadSpeed));
            Raise(nameof(IsActive));
        }
    }

    private double _uploadSpeed;
    public double UploadSpeed
    {
        get => _uploadSpeed;
        set
        {
            if (_uploadSpeed == value) return;
            _uploadSpeed = value;
            Raise();
            Raise(nameof(IsActive));
        }
    }

    private int _totalPeers;
    public int TotalPeers
    {
        get => _totalPeers;
        set
        {
            if (_totalPeers == value) return;
            _totalPeers = value;
            Raise();
        }
    }

    private int _activePeers;
    public int ActivePeers
    {
        get => _activePeers;
        set
        {
            if (_activePeers == value) return;
            _activePeers = value;
            Raise();
            Raise(nameof(IsActive));
        }
    }

    private int _connectedSeeders;
    public int ConnectedSeeders
    {
        get => _connectedSeeders;
        set
        {
            if (_connectedSeeders == value) return;
            _connectedSeeders = value;
            Raise();
        }
    }

    public IReadOnlyList<TorrentFile> FileStats { get; init; } = [];

    public string Id => string.IsNullOrEmpty(Hash) ? $"{Timestamp}:{DisplayTitle}" : Hash;
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Title) ? Title.Trim()
        : !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : "Torrent";
    public IReadOnlyList<TorrentFile> AllFiles
    {
        get
        {
            if (FileStats.Count > 0)
                return FileStats.OrderBy(file => file.Id).ToArray();

            if (string.IsNullOrWhiteSpace(Data))
                return [];

            try
            {
                using var document = JsonDocument.Parse(Data);
                var root = document.RootElement;
                if (!TryProperty(root, out var torrServer, "TorrServer", "torrServer")
                    || !TryProperty(torrServer, out var files, "Files", "files")
                    || files.ValueKind != JsonValueKind.Array)
                    return [];

                return files.EnumerateArray()
                    .Select(TorrentFileJsonConverter.Read)
                    .OrderBy(file => file.Id)
                    .ToArray();
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }

    // W10.16: Posters card Watch button enablement, mirroring Swift
    // TorrentPosterCard's `.disabled(torrent.playableFiles.isEmpty)`.
    public bool HasPlayableFile => PlayableFiles.Count > 0;

    // W10.16: list-row / poster-card secondary line. TorrServer returns an
    // empty Category until metadata resolves, and the old "Category · Stat"
    // Run pair rendered a leading separator in that case.
    public string SecondaryLine => string.IsNullOrWhiteSpace(Category) ? StatString : $"{Category} · {StatString}";
    public IReadOnlyList<TorrentFile> PlayableFiles => AllFiles.Where(file => file.IsPlayable).ToArray();
    public bool IsActive => DownloadSpeed > 0 || UploadSpeed > 0 || ActivePeers > 0 || Stat is >= 1 and <= 3;
    // LIB-5: Swift-parity StatusKind derived from the TorrServer Stat
    // integer (LibraryPresentationSupport.swift:144-161). Drives the
    // localized status word in the row / detail header.
    public TorrentStatusKind StatusKind => Stat switch
    {
        0 => TorrentStatusKind.Added,
        1 => TorrentStatusKind.FetchingMetadata,
        2 => TorrentStatusKind.Buffering,
        3 => TorrentStatusKind.Streaming,
        4 => TorrentStatusKind.Closed,
        5 => TorrentStatusKind.Ready,
        _ => TorrentStatusKind.Unknown,
    };
    // LIB-5: Swift LibraryCards.swift:309 — drives the trailing speed
    // chip Visibility so an idle torrent collapses its download-speed
    // text cleanly without leaving a stray "0 KB/s" on the row.
    public bool HasDownloadSpeed => DownloadSpeed > 0;
    public double? Progress => TorrentSize > 0 && LoadedSize > 0
        ? Math.Clamp((double)LoadedSize / TorrentSize, 0, 1) : null;
    public double? MenuBufferProgress => TorrentSize > 0
        ? Math.Clamp((double)LoadedSize / TorrentSize, 0, 1) : null;
    public double? BufferingProgress => PreloadSize > 0
        ? Math.Clamp((double)PreloadedBytes / PreloadSize, 0, 1) : null;

    public string? ResolutionLabel
    {
        get
        {
            var source = (new[] { DisplayTitle }.Concat(AllFiles.Select(file => file.DisplayName)));
            var text = string.Join(' ', source).ToLowerInvariant();
            if (text.Contains("2160p") || text.Contains("4k")) return "4K";
            if (text.Contains("1440p")) return "1440p";
            if (text.Contains("1080p")) return "1080p";
            if (text.Contains("720p")) return "720p";
            if (text.Contains("480p")) return "480p";
            return null;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>PM-011: re-run the row's speed converter after a unit change.</summary>
    public void NotifySpeedDisplayChanged() => Raise(nameof(DownloadSpeed));

    private void Raise([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    internal static bool TryProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (names.Any(name => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}

internal sealed class NativeTorrentJsonConverter : JsonConverter<NativeTorrent>
{
    public override NativeTorrent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var json = document.RootElement;
        var files = ReadFiles(json);
        return new NativeTorrent
        {
            Title = ReadString(json, "title", "Title") ?? "",
            Category = ReadString(json, "category", "Category") ?? "",
            Poster = ReadString(json, "poster", "Poster") ?? "",
            Data = ReadString(json, "data", "Data"),
            Timestamp = ReadInt64(json, "timestamp", "Timestamp"),
            Name = ReadString(json, "name", "Name"),
            Hash = ReadString(json, "hash", "Hash") ?? "",
            Stat = ReadInt32(json, "stat", "Stat"),
            StatString = ReadString(json, "stat_string", "StatString") ?? "",
            LoadedSize = ReadInt64(json, "loaded_size", "LoadedSize"),
            TorrentSize = ReadInt64(json, "torrent_size", "TorrentSize", fallback: ReadInt64(json, "loaded_size", "LoadedSize")),
            PreloadedBytes = ReadInt64(json, "preloaded_bytes", "PreloadedBytes"),
            PreloadSize = ReadInt64(json, "preload_size", "PreloadSize"),
            DownloadSpeed = ReadDouble(json, "download_speed", "DownloadSpeed"),
            UploadSpeed = ReadDouble(json, "upload_speed", "UploadSpeed"),
            TotalPeers = ReadInt32(json, "total_peers", "TotalPeers"),
            ActivePeers = ReadInt32(json, "active_peers", "ActivePeers"),
            ConnectedSeeders = ReadInt32(json, "connected_seeders", "ConnectedSeeders"),
            FileStats = files
        };
    }

    public override void Write(Utf8JsonWriter writer, NativeTorrent value, JsonSerializerOptions options)
        => throw new NotSupportedException("NativeTorrent is a read-only TorrServer response model.");

    private static IReadOnlyList<TorrentFile> ReadFiles(JsonElement json)
    {
        if (NativeTorrent.TryProperty(json, out var files, "file_stats", "FileStats")
            && files.ValueKind == JsonValueKind.Array)
            return files.EnumerateArray().Select(TorrentFileJsonConverter.Read).ToArray();
        return [];
    }

    private static string? ReadString(JsonElement json, params string[] names)
        => NativeTorrent.TryProperty(json, out var value, names) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long ReadInt64(JsonElement json, string first, string second, long fallback = 0)
        => NativeTorrent.TryProperty(json, out var value, first, second)
            && value.TryGetInt64(out var number) ? number : fallback;

    private static int ReadInt32(JsonElement json, string first, string second)
        => NativeTorrent.TryProperty(json, out var value, first, second)
            && value.TryGetInt32(out var number) ? number : 0;

    private static double ReadDouble(JsonElement json, string first, string second)
        => NativeTorrent.TryProperty(json, out var value, first, second)
            && value.TryGetDouble(out var number) ? number : 0;
}

internal static class TorrentFileJsonConverter
{
    public static TorrentFile Read(JsonElement json)
    {
        var id = NativeTorrent.TryProperty(json, out var idValue, "id", "Id")
            && idValue.TryGetInt32(out var parsedId) ? parsedId : 0;
        var path = NativeTorrent.TryProperty(json, out var pathValue, "path", "Path")
            && pathValue.ValueKind == JsonValueKind.String ? pathValue.GetString() ?? "" : "";
        var length = NativeTorrent.TryProperty(json, out var lengthValue, "length", "Length")
            && lengthValue.TryGetInt64(out var parsedLength) ? parsedLength : 0;
        return new TorrentFile(id, path, length);
    }
}

public sealed record TorrServerCacheState(long Capacity, long Filled, string Hash);

public sealed class TorrServerVersion : IComparable<TorrServerVersion>, IEquatable<TorrServerVersion>
{
    private readonly int[] _components;

    private TorrServerVersion(string displayName, int[] components)
    {
        DisplayName = displayName;
        _components = components;
    }

    public string DisplayName { get; }

    public static TorrServerVersion? Parse(string? text)
    {
        if (text is null) return null;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"(?i)matrix\.([0-9]+(?:\.[0-9]+)*)");
        if (!match.Success) return null;
        var components = match.Groups[1].Value.Split('.').Select(part =>
            int.TryParse(part, out var value) ? (int?)value : null).ToArray();
        if (components.Length == 0 || components.Any(value => value is null)) return null;
        var version = match.Groups[1].Value;
        return new TorrServerVersion($"MatriX.{version}", components.Select(value => value!.Value).ToArray());
    }

    public int CompareTo(TorrServerVersion? other)
    {
        if (other is null) return 1;
        var length = Math.Max(_components.Length, other._components.Length);
        for (var index = 0; index < length; index++)
        {
            var left = index < _components.Length ? _components[index] : 0;
            var right = index < other._components.Length ? other._components[index] : 0;
            var comparison = left.CompareTo(right);
            if (comparison != 0) return comparison;
        }
        return 0;
    }

    public bool Equals(TorrServerVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is TorrServerVersion other && Equals(other);
    public override int GetHashCode()
    {
        var lastSignificant = Array.FindLastIndex(_components, component => component != 0);
        var hash = new HashCode();
        for (var index = 0; index <= lastSignificant; index++) hash.Add(_components[index]);
        return hash.ToHashCode();
    }
    public static bool operator <(TorrServerVersion left, TorrServerVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(TorrServerVersion left, TorrServerVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(TorrServerVersion left, TorrServerVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(TorrServerVersion left, TorrServerVersion right) => left.CompareTo(right) >= 0;
}

public sealed record TorrServerAvailableUpdate(string InstalledVersion, string LatestVersion, Uri ReleaseUrl);

public sealed class TorrServerSettingsSnapshot
{
    private readonly JsonObject _raw;

    private TorrServerSettingsSnapshot(JsonObject raw)
    {
        _raw = (JsonObject)raw.DeepClone();
        CacheSize = ReadInt64("cacheSize", "CacheSize");
        ReaderReadAhead = ReadInt32(95, "readerReadAHead", "ReaderReadAHead");
        PreloadCache = ReadInt32(50, "preloadCache", "PreloadCache");
        UseDisk = ReadBoolean(false, "useDisk", "UseDisk");
        TorrentsSavePath = ReadString("torrentsSavePath", "TorrentsSavePath") ?? "";
        RemoveCacheOnDrop = ReadBoolean(false, "removeCacheOnDrop", "RemoveCacheOnDrop");
    }

    public long CacheSize { get; }
    public int ReaderReadAhead { get; }
    public int PreloadCache { get; }
    public bool UseDisk { get; }
    public string TorrentsSavePath { get; }
    public bool RemoveCacheOnDrop { get; }

    public static TorrServerSettingsSnapshot Parse(ReadOnlySpan<byte> json)
    {
        var node = JsonNode.Parse(json) as JsonObject
            ?? throw new JsonException("TorrServer returned invalid settings data.");
        return new TorrServerSettingsSnapshot(node);
    }

    public TorrServerSettingsDraft Draft => new TorrServerSettingsDraft(
        CacheSizeMB: Math.Max((int)(CacheSize / 1_048_576), 1),
        ReaderReadAhead: ReaderReadAhead,
        PreloadCache: PreloadCache,
        UseDisk: UseDisk,
        TorrentsSavePath: TorrentsSavePath,
        RemoveCacheOnDrop: RemoveCacheOnDrop).Normalized;

    public byte[] SerializeWith(TorrServerSettingsDraft draft)
    {
        var normalized = draft.Normalized;
        var copy = (JsonObject)_raw.DeepClone();
        copy["CacheSize"] = (long)normalized.CacheSizeMB * 1_048_576;
        copy["ReaderReadAHead"] = normalized.ReaderReadAhead;
        copy["PreloadCache"] = normalized.PreloadCache;
        copy["UseDisk"] = normalized.UseDisk;
        copy["TorrentsSavePath"] = normalized.TorrentsSavePath;
        copy["RemoveCacheOnDrop"] = normalized.RemoveCacheOnDrop;
        return JsonSerializer.SerializeToUtf8Bytes(copy);
    }

    private JsonNode? Value(params string[] names)
        => _raw.FirstOrDefault(pair => names.Any(name => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))).Value;

    private long ReadInt64(params string[] names)
        => Value(names) is JsonValue value && value.TryGetValue<long>(out var result) ? result : 0;

    private int ReadInt32(int fallback, params string[] names)
        => Value(names) is JsonValue value && value.TryGetValue<int>(out var result) ? result : fallback;

    private bool ReadBoolean(bool fallback, params string[] names)
        => Value(names) is JsonValue value && value.TryGetValue<bool>(out var result) ? result : fallback;

    private string? ReadString(params string[] names)
        => Value(names) is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;
}

public sealed record TorrServerSettingsDraft(
    int CacheSizeMB = 64,
    int ReaderReadAhead = 95,
    int PreloadCache = 50,
    bool UseDisk = false,
    string TorrentsSavePath = "",
    bool RemoveCacheOnDrop = false)
{
    public TorrServerSettingsDraft Normalized => this with
    {
        CacheSizeMB = Math.Clamp(CacheSizeMB, 16, 4096),
        ReaderReadAhead = Math.Clamp(ReaderReadAhead, 5, 100),
        PreloadCache = Math.Clamp(PreloadCache, 0, 100),
        TorrentsSavePath = TorrentsSavePath.Trim()
    };

    public int TrailingCachePercent => 100 - Normalized.ReaderReadAhead;
    public int PreloadSizeMB => (int)Math.Round(Normalized.CacheSizeMB * Normalized.PreloadCache / 100d);
}
