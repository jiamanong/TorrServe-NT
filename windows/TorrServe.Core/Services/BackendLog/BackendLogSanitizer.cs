using System;
using System.Text.RegularExpressions;

namespace TorrServe.Core.Services.BackendLog;

/// <summary>
/// Removes secrets and private URL parameters before a log entry is written.
/// Logging call sites must still avoid payloads, torrent bytes and full URLs;
/// this scrubber is the last line of defence, not a reason to log them.
/// </summary>
public static class BackendLogSanitizer
{
    private static readonly Regex HeaderRegex = new(
        @"(?i)\b(authorization|proxy-authorization|cookie|set-cookie|x-api-key|x-auth-token)\s*[:=]\s*[^\r\n]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BearerRegex = new(
        @"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{6,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex KeyValueRegex = new(
        @"(?i)((?:api[_-]?key|apikey|access[_-]?token|refresh[_-]?token|token|password|passwd|pwd|secret|client[_-]?secret|cookie|authorization|session[_-]?id|session|sig|signature|auth)\s*[""']?\s*[:=]\s*[""']?)([^""'\s,&;}]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UrlQueryRegex = new(
        @"(?i)\b((?:https?|wss?)://[^\s?#""'<>]+)[?#][^\s""'<>]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MagnetRegex = new(
        @"(?i)\bmagnet:\?[^\s""'<>]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JwtRegex = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SkKeyRegex = new(
        @"\bsk-[A-Za-z0-9_-]{16,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LongHexRegex = new(
        @"\b[A-Fa-f0-9]{32,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UserProfileRegex = new(
        @"(?i)\b[A-Z]:\\Users\\[^\\\s""'<>]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ControlCharsRegex = new(
        @"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Sanitize(string? value, int maxLength = 4000)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (maxLength < 1) maxLength = 1;

        var text = value;
        text = HeaderRegex.Replace(text, "$1: <redacted>");
        text = BearerRegex.Replace(text, "$1 <redacted>");
        text = KeyValueRegex.Replace(text, "$1<redacted>");
        text = UrlQueryRegex.Replace(text, "$1?<redacted>");
        text = MagnetRegex.Replace(text, "magnet:<redacted>");
        text = JwtRegex.Replace(text, "<redacted>");
        text = SkKeyRegex.Replace(text, "<redacted>");
        text = LongHexRegex.Replace(text, "<redacted>");
        text = UserProfileRegex.Replace(text, "%USERPROFILE%");
        text = ControlCharsRegex.Replace(text, " ");

        if (text.Length > maxLength)
        {
            const string suffix = "...<truncated>";
            text = maxLength <= suffix.Length
                ? text[..maxLength]
                : text[..(maxLength - suffix.Length)] + suffix;
        }
        return text;
    }

    public static string SanitizeSingleLine(string? value, int maxLength = 4000)
    {
        var text = Sanitize(value, maxLength);
        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }
}
