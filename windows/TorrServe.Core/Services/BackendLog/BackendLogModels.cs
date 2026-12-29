using System;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services.BackendLog;

public enum BackendLogLevel
{
    Trace = 0,
    Debug = 1,
    Information = 2,
    Warning = 3,
    Error = 4,
    Critical = 5,
}

public sealed record BackendLogEntry(
    DateTimeOffset TimestampUtc,
    BackendLogLevel Level,
    string Category,
    string Message,
    Exception? Exception = null);

public interface IBackendLogger
{
    bool IsEnabled(BackendLogLevel level);
    void Log(BackendLogLevel level, string category, string message, Exception? exception = null);
    Task FlushAsync(CancellationToken cancellationToken = default);
}

public static class BackendLoggerExtensions
{
    public static void Trace(this IBackendLogger logger, string category, string message)
        => logger.Log(BackendLogLevel.Trace, category, message);
    public static void Debug(this IBackendLogger logger, string category, string message)
        => logger.Log(BackendLogLevel.Debug, category, message);
    public static void Information(this IBackendLogger logger, string category, string message)
        => logger.Log(BackendLogLevel.Information, category, message);
    public static void Warning(this IBackendLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(BackendLogLevel.Warning, category, message, exception);
    public static void Error(this IBackendLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(BackendLogLevel.Error, category, message, exception);
    public static void Critical(this IBackendLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(BackendLogLevel.Critical, category, message, exception);
    public static bool IsDebugEnabled(this IBackendLogger logger) => logger.IsEnabled(BackendLogLevel.Debug);
}

public sealed class NullBackendLogger : IBackendLogger
{
    public static readonly NullBackendLogger Instance = new();

    public bool IsEnabled(BackendLogLevel level) => false;

    public void Log(BackendLogLevel level, string category, string message, Exception? exception = null) { }

    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public static class BackendLogLevelParser
{
    public static BackendLogLevel ParseOrDefault(string? value, BackendLogLevel fallback = BackendLogLevel.Information)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return Enum.TryParse<BackendLogLevel>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;
    }
}
