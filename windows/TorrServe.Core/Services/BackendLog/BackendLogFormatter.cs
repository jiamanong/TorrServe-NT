using System;
using System.Globalization;
using System.Text;

namespace TorrServe.Core.Services.BackendLog;

public static class BackendLogFormatter
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Format(BackendLogEntry entry, int maxTextLength = 4000)
    {
        var timestamp = entry.TimestampUtc.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        var category = BackendLogSanitizer.SanitizeSingleLine(entry.Category, 80).Trim();
        if (category.Length == 0) category = "General";
        var message = BackendLogSanitizer.SanitizeSingleLine(entry.Message, maxTextLength);
        if (message.Length == 0) message = "<empty>";

        var builder = new StringBuilder();
        builder.Append(timestamp)
            .Append(" [")
            .Append(entry.Level.ToString())
            .Append("] [")
            .Append(category)
            .Append("] ")
            .Append(message);

        if (entry.Exception is not null)
        {
            var exceptionText = BackendLogSanitizer.Sanitize(entry.Exception.ToString(), maxTextLength)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n');
            foreach (var line in exceptionText.Split('\n'))
            {
                builder.Append('\n').Append("    ").Append(line);
            }
        }
        return builder.ToString();
    }
}
