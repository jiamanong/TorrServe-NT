using System;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace TorrServe.Core.Services.AppUpdates;

/// <summary>
/// Semantic version used by the application self-update feed. Supports
/// major.minor.patch, optional prerelease identifiers and build metadata.
/// Prerelease comparison follows SemVer 2.0 so 1.0.0-beta.4 &gt; 1.0.0-beta.3
/// and a stable release is newer than any prerelease of the same version.
/// </summary>
public sealed class AppSemanticVersion : IComparable<AppSemanticVersion>, IEquatable<AppSemanticVersion>
{
    private static readonly Regex Pattern = new(
        @"^(?<major>0|[1-9][0-9]*)\.(?<minor>0|[1-9][0-9]*)\.(?<patch>0|[1-9][0-9]*)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+(?<build>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? Prerelease { get; }
    public bool IsPrerelease => Prerelease is not null;

    private AppSemanticVersion(int major, int minor, int patch, string? prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease;
    }

    public static bool TryParse(string? text, out AppSemanticVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var match = Pattern.Match(text.Trim());
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;
        var pre = match.Groups["pre"].Success ? match.Groups["pre"].Value : null;
        version = new AppSemanticVersion(major, minor, patch, pre);
        return true;
    }

    public static AppSemanticVersion Parse(string text)
        => TryParse(text, out var version) && version is not null
            ? version
            : throw new FormatException($"'{text}' is not a valid semantic version.");

    /// <summary>Parses a release tag such as <c>v1.0.0-beta.4</c>.</summary>
    public static AppSemanticVersion? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var trimmed = tag.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) trimmed = trimmed[1..];
        return TryParse(trimmed, out var version) ? version : null;
    }

    /// <summary>
    /// Reads the informational assembly version produced by the SDK from the
    /// project Version property. Build metadata after '+' is ignored.
    /// </summary>
    public static AppSemanticVersion? FromAssembly(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var text = informational ?? assembly.GetName().Version?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        var plus = text.IndexOf('+');
        if (plus >= 0) text = text[..plus];
        return TryParse(text, out var version) ? version : null;
    }

    public override string ToString()
        => IsPrerelease ? $"{Major}.{Minor}.{Patch}-{Prerelease}" : $"{Major}.{Minor}.{Patch}";

    public int CompareTo(AppSemanticVersion? other)
    {
        if (other is null) return 1;
        var compare = Major.CompareTo(other.Major);
        if (compare != 0) return compare;
        compare = Minor.CompareTo(other.Minor);
        if (compare != 0) return compare;
        compare = Patch.CompareTo(other.Patch);
        if (compare != 0) return compare;
        if (Prerelease is null && other.Prerelease is null) return 0;
        if (Prerelease is null) return 1;
        if (other.Prerelease is null) return -1;
        var left = Prerelease.Split('.');
        var right = other.Prerelease.Split('.');
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var leftNumeric = int.TryParse(left[i], NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
            var rightNumeric = int.TryParse(right[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);
            if (leftNumeric && rightNumeric)
            {
                compare = leftNumber.CompareTo(rightNumber);
            }
            else if (leftNumeric)
            {
                compare = -1; // numeric identifier has lower precedence than alphanumeric
            }
            else if (rightNumeric)
            {
                compare = 1;
            }
            else
            {
                compare = string.CompareOrdinal(left[i], right[i]);
            }
            if (compare != 0) return compare;
        }
        return left.Length.CompareTo(right.Length);
    }

    public bool Equals(AppSemanticVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is AppSemanticVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);
}
