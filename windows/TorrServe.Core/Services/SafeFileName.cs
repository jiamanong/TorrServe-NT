using System.Text;

namespace TorrServe.Core.Services;

/// <summary>
/// F-02 / N-01: single Windows-safe file-name policy. Turns untrusted display
/// names into one NTFS-safe path component (no alternate data stream colon,
/// no reserved device names, no trailing dot/space, capped length, extension
/// kept) and resolves deterministic " (2)"…" (9999)" collision suffixes for
/// offline download destinations. The original display name is never changed.
/// </summary>
public static class SafeFileName
{
    public const int MaxFileNameLength = 120;
    public const int MaxCollisionSuffix = 9999;
    public const string FallbackName = "download";
    public const string PartialFileSuffix = ".torrserve-part";

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Safe file-name component for an offline download. Preserves the last
    /// extension, strips directory segments, replaces forbidden and control
    /// characters with '_', trims trailing dots/spaces and prefixes reserved
    /// device names with '_'. Empty input falls back to "download".
    /// </summary>
    public static string SanitizeFileName(string? displayName)
    {
        var (stem, extension) = SplitSanitized(displayName);
        return FitLength(stem, extension, MaxFileNameLength);
    }

    /// <summary>
    /// Destination file name for a torrent file: the original <c>{id}_</c>
    /// prefix (ParseFileIdFromDestination depends on it) plus the sanitized
    /// display name, capped to <see cref="MaxFileNameLength"/> in total.
    /// </summary>
    public static string BuildFileName(int fileId, string? displayName)
    {
        var (stem, extension) = SplitSanitized(displayName);
        return FitLength($"{fileId}_{stem}", extension, MaxFileNameLength);
    }

    /// <summary>
    /// Jackett multipart .torrent name (title without the ".torrent" suffix).
    /// Keeps the historical JackettClient behavior: forbidden characters
    /// (including '%') become spaces, no extension is preserved.
    /// </summary>
    public static string SanitizeTorrentTitle(string title)
    {
        var name = ReplaceForbidden(title ?? string.Empty, ' ', includePercent: true).Trim().TrimEnd('.', ' ');
        if (name.Length > MaxFileNameLength) name = name[..MaxFileNameLength].TrimEnd('.', ' ');
        if (name.Length == 0) return FallbackName;
        var baseName = name.Split('.')[0].TrimEnd('.', ' ');
        return IsReservedDeviceName(baseName) ? "_" + name : name;
    }

    /// <summary>True when the stem (anything before the first dot) is a Windows reserved device name.</summary>
    public static bool IsReservedDeviceName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var firstSegment = name.Split('.')[0].TrimEnd(' ', '.');
        return ReservedDeviceNames.Contains(firstSegment);
    }

    /// <summary>Inserts " (n)" before the extension: "name.ext" -> "name (2).ext".</summary>
    public static string WithCollisionSuffix(string fileName, int suffix)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(suffix, 2);
        var (stem, extension) = SplitExtension(fileName);
        return $"{stem} ({suffix}){extension}";
    }

    /// <summary>
    /// True when <paramref name="candidatePath"/> is either the preferred
    /// destination or a " (2)"…" (9999)" collision variant of it in the same
    /// directory (same {id}_ family).
    /// </summary>
    public static bool BelongsToDestinationFamily(string preferredPath, string candidatePath)
    {
        if (string.Equals(preferredPath, candidatePath, StringComparison.OrdinalIgnoreCase)) return true;
        var preferredDir = Path.GetDirectoryName(preferredPath) ?? string.Empty;
        var candidateDir = Path.GetDirectoryName(candidatePath) ?? string.Empty;
        if (!string.Equals(preferredDir, candidateDir, StringComparison.OrdinalIgnoreCase)) return false;

        var (stem, extension) = SplitExtension(Path.GetFileName(preferredPath));
        var prefix = stem + " (";
        var candidateName = Path.GetFileName(candidatePath);
        if (candidateName.Length < prefix.Length + extension.Length + 2) return false;
        if (!candidateName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!candidateName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
        var closeParen = candidateName.Length - extension.Length - 1;
        if (closeParen <= prefix.Length || candidateName[closeParen] != ')') return false;
        var number = candidateName[prefix.Length..closeParen];
        if (number[0] == '0' || !int.TryParse(number, out var value)) return false;
        return value is >= 2 and <= MaxCollisionSuffix;
    }

    /// <summary>
    /// Resolves the first destination in the " (2)"…" (9999)" family that
    /// does not collide with an existing file, an existing .torrserve-part
    /// sibling or an in-memory occupied path. Returns the preferred full path
    /// when it is free. Throws <see cref="IOException"/> when every suffix is
    /// taken (fail closed instead of overwriting).
    /// </summary>
    public static string ResolveAvailableDestination(
        string directory,
        string fileName,
        IReadOnlyCollection<string>? occupiedPaths = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        var occupied = occupiedPaths is null || occupiedPaths.Count == 0
            ? null
            : new HashSet<string>(occupiedPaths, StringComparer.OrdinalIgnoreCase);

        var preferred = Path.Combine(directory, fileName);
        if (IsDestinationAvailable(preferred, occupied)) return preferred;
        for (var suffix = 2; suffix <= MaxCollisionSuffix; suffix++)
        {
            var candidate = Path.Combine(directory, WithCollisionSuffix(fileName, suffix));
            if (IsDestinationAvailable(candidate, occupied)) return candidate;
        }
        throw new IOException(
            $"No available destination file name for \"{fileName}\" after {MaxCollisionSuffix} collision attempts.");
    }

    /// <summary>True when neither the destination, its .torrserve-part sibling nor an occupied path claims the slot.</summary>
    public static bool IsDestinationAvailable(string destinationPath, IReadOnlyCollection<string>? occupiedPaths = null)
    {
        if (File.Exists(destinationPath)) return false;
        if (File.Exists(destinationPath + PartialFileSuffix)) return false;
        if (occupiedPaths is null) return true;
        foreach (var occupied in occupiedPaths)
        {
            if (string.Equals(occupied, destinationPath, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static bool IsDestinationAvailable(string destinationPath, HashSet<string>? occupied)
    {
        if (File.Exists(destinationPath)) return false;
        if (File.Exists(destinationPath + PartialFileSuffix)) return false;
        return occupied is null || !occupied.Contains(destinationPath);
    }

    private static (string Stem, string Extension) SplitSanitized(string? displayName)
    {
        var raw = displayName ?? string.Empty;
        var separator = raw.LastIndexOfAny(['\\', '/']);
        var name = separator >= 0 ? raw[(separator + 1)..] : raw;
        name = ReplaceForbidden(name, '_', includePercent: false).Trim().TrimEnd('.', ' ');
        if (name.Length == 0) return (FallbackName, string.Empty);

        var (stem, extension) = SplitExtension(name);
        stem = stem.TrimEnd('.', ' ');
        if (stem.Length == 0) stem = FallbackName;
        if (IsReservedDeviceName(stem)) stem = "_" + stem;
        return (stem, extension);
    }

    private static (string Stem, string Extension) SplitExtension(string fileName)
    {
        var lastDot = fileName.LastIndexOf('.');
        var hasExtension = lastDot > 0 && lastDot < fileName.Length - 1;
        return hasExtension
            ? (fileName[..lastDot], fileName[lastDot..])
            : (fileName, string.Empty);
    }

    private static string FitLength(string stem, string extension, int maxLength)
    {
        if (stem.Length + extension.Length <= maxLength) return stem + extension;
        if (extension.Length >= maxLength) return extension[..maxLength];
        var maxStem = maxLength - extension.Length;
        var trimmed = stem.Length > maxStem ? stem[..maxStem].TrimEnd('.', ' ') : stem;
        if (trimmed.Length == 0) trimmed = FallbackName[..Math.Min(FallbackName.Length, maxStem)];
        return trimmed + extension;
    }

    private static string ReplaceForbidden(string value, char replacement, bool includePercent)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character < 0x20 || char.IsControl(character) || IsForbidden(character)
                || (includePercent && character == '%'))
            {
                builder.Append(replacement);
            }
            else
            {
                builder.Append(character);
            }
        }
        return builder.ToString();
    }

    private static bool IsForbidden(char character)
        => character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';
}
