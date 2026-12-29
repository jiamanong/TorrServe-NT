using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Core.Services.TorrentMetainfo;

namespace TorrServe.Core.Services;

/// <summary>
/// Typed failure categories for the search-result add pipeline. Callers map
/// this enum to user-facing text instead of matching exception message text.
/// </summary>
public enum TorrentAddError
{
    InvalidConfiguration,
    InvalidEndpoint,
    OriginPolicy,
    Dns,
    Connect,
    Timeout,
    Http,
    Authentication,
    MalformedBencode,
    Unsupported,
    InvalidMetadata,
    ResourceLimit,
    Cancelled,
    Unexpected,
}

/// <summary>Pipeline stage that produced a <see cref="TorrentDiagnostic"/>.</summary>
public enum TorrentAddStage
{
    Request,
    Prepare,
    Download,
    Validate,
    Add,
    Upload,
}

/// <summary>
/// Structured, secret-free description of a Jackett/search/torrent failure.
/// Attached to the thrown exception through <see cref="ExceptionDataKey"/>
/// so the existing exception types (InvalidDataException, HttpRequestException,
/// ArgumentException) stay backward compatible while callers still get a typed
/// category and stage.
/// </summary>
public sealed record TorrentDiagnostic(
    TorrentAddError Error,
    TorrentAddStage Stage,
    string Code,
    string Message,
    int? HttpStatus = null)
{
    public const string ExceptionDataKey = "TorrServe.TorrentAddDiagnostic";

    public string ErrorCategory => TorrentAddDiagnostics.ErrorCode(Error);

    public string Describe() => $"stage={TorrentAddDiagnostics.StageCode(Stage)} error={ErrorCategory} code={Code}";

    public string DescribeForLog()
        => $"{Describe()} message={TorrentAddDiagnostics.RedactSecrets(Message)}";
}

public static class TorrentAddDiagnostics
{
    private static readonly Regex UrlUserInfoPattern = new(
        @"(?i)\b([a-z][a-z0-9+.-]*://)([^/\s@""'<>]+)@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SecretQueryPattern = new(
        @"(?i)\b((?:jackett_)?api[_-]?key|passkey|token|secret)=([^&\s""'<>]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MagnetPattern = new(
        @"(?i)\bmagnet:\?[^\s""'<>]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string ErrorCode(TorrentAddError error) => error switch
    {
        TorrentAddError.InvalidConfiguration => "invalid-config",
        TorrentAddError.InvalidEndpoint => "endpoint",
        TorrentAddError.OriginPolicy => "origin-policy",
        TorrentAddError.Dns => "dns",
        TorrentAddError.Connect => "connect",
        TorrentAddError.Timeout => "timeout",
        TorrentAddError.Http => "http",
        TorrentAddError.Authentication => "auth",
        TorrentAddError.MalformedBencode => "malformed-bencode",
        TorrentAddError.Unsupported => "unsupported",
        TorrentAddError.InvalidMetadata => "invalid-metadata",
        TorrentAddError.ResourceLimit => "resource-limit",
        TorrentAddError.Cancelled => "cancellation",
        _ => "unexpected",
    };

    public static string StageCode(TorrentAddStage stage) => stage.ToString().ToLowerInvariant();

    public static InvalidDataException InvalidData(TorrentDiagnostic diagnostic, Exception? inner = null)
    {
        var exception = new InvalidDataException(diagnostic.Message, inner);
        exception.Data[TorrentDiagnostic.ExceptionDataKey] = diagnostic;
        return exception;
    }

    public static HttpRequestException Http(TorrentDiagnostic diagnostic, HttpStatusCode? status = null, Exception? inner = null)
    {
        var exception = new HttpRequestException(diagnostic.Message, inner, status);
        exception.Data[TorrentDiagnostic.ExceptionDataKey] = diagnostic;
        return exception;
    }

    public static ArgumentException InvalidArgument(TorrentDiagnostic diagnostic, string? paramName = null)
    {
        var exception = paramName is null
            ? new ArgumentException(diagnostic.Message)
            : new ArgumentException(diagnostic.Message, paramName);
        exception.Data[TorrentDiagnostic.ExceptionDataKey] = diagnostic;
        return exception;
    }

    public static bool TryGet(Exception? exception, out TorrentDiagnostic diagnostic)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Data[TorrentDiagnostic.ExceptionDataKey] is TorrentDiagnostic attached)
            {
                diagnostic = attached;
                return true;
            }
        }
        diagnostic = null!;
        return false;
    }

    public static TorrentDiagnostic GetTorrentAddDiagnostic(Exception exception, TorrentAddStage fallbackStage = TorrentAddStage.Add)
    {
        if (exception is null) throw new ArgumentNullException(nameof(exception));
        return TryGet(exception, out var diagnostic) ? diagnostic : Classify(exception, fallbackStage);
    }

    /// <summary>
    /// Classifies an exception by runtime type, HTTP status, socket error code
    /// and inner exception chain only. Exception message text is never parsed.
    /// </summary>
    public static TorrentDiagnostic Classify(Exception exception, TorrentAddStage stage = TorrentAddStage.Add)
    {
        switch (exception)
        {
            case OperationCanceledException:
                return new(TorrentAddError.Cancelled, stage, "cancelled", "The operation was cancelled.");
            case TorrentMetainfoFormatException format:
                return FromFormatReason(format.ReasonCode, stage);
            case HttpRequestException http:
                return ClassifyHttp(http, stage);
            case TimeoutException:
                return new(TorrentAddError.Timeout, stage, "timeout", "The server did not respond in time.");
            case ArgumentException:
                return new(TorrentAddError.InvalidConfiguration, stage, "invalid-configuration", "Check the server address and settings.");
            case InvalidDataException:
                return new(TorrentAddError.InvalidMetadata, stage, "invalid-data", "The server response could not be validated.");
            default:
                return new(TorrentAddError.Unexpected, stage, "unexpected", "An unexpected error occurred.");
        }
    }

    /// <summary>Maps a torrent metainfo/bencode rejection reason to its typed category.</summary>
    public static TorrentDiagnostic FromFormatReason(string? reasonCode, TorrentAddStage stage = TorrentAddStage.Validate)
    {
        var code = reasonCode ?? "unexpected";
        var (error, message) = MapFormatReason(code);
        return new TorrentDiagnostic(error, stage, code, message);
    }

    /// <summary>
    /// Classifies a transport failure using <see cref="HttpRequestException.HttpRequestError"/>,
    /// inner exception types and <see cref="SocketException.SocketErrorCode"/>.
    /// </summary>
    public static TorrentDiagnostic ClassifyTransport(HttpRequestException error, TorrentAddStage stage, Uri? requestUri)
    {
        if (error.HttpRequestError == HttpRequestError.NameResolutionError)
            return new(TorrentAddError.Dns, stage, "dns", "Host unreachable — the server address could not be resolved.");
        if (error.HttpRequestError == HttpRequestError.SecureConnectionError)
            return new(TorrentAddError.Connect, stage, "tls", "TLS error — could not establish a secure connection to the server.");
        for (var current = (Exception?)error; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
                return new(TorrentAddError.Connect, stage, "tls", "TLS error — could not establish a secure connection to the server.");
            if (current is SocketException socket)
            {
                if (socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
                    return new(TorrentAddError.Dns, stage, "dns", "Host unreachable — the server address could not be resolved.");
                // SocketsHttpHandler reports handshake resets as SocketException before
                // any application data flows; over HTTPS this is a secure-channel failure.
                if (socket.SocketErrorCode == SocketError.ConnectionReset
                    && requestUri is not null
                    && requestUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    return new(TorrentAddError.Connect, stage, "tls", "TLS error — could not establish a secure connection to the server.");
                return new(TorrentAddError.Connect, stage, "connect", "Host unreachable — could not connect to the server.");
            }
            if (current is TimeoutException)
                return new(TorrentAddError.Timeout, stage, "timeout", "Jackett did not respond in time. Check the address and try again.");
        }
        return new(TorrentAddError.Connect, stage, "connect", "Host unreachable — could not connect to the server.");
    }

    /// <summary>Strips userinfo, secret query values, magnets and profiles before logging.</summary>
    public static string RedactSecrets(string? value, int maxLength = 300)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var text = UrlUserInfoPattern.Replace(value, "$1***@");
        text = SecretQueryPattern.Replace(text, "$1=***");
        text = MagnetPattern.Replace(text, "magnet:<redacted>");
        return BackendLogSanitizer.SanitizeSingleLine(text, maxLength);
    }

    private static TorrentDiagnostic ClassifyHttp(HttpRequestException error, TorrentAddStage stage)
    {
        if (error.StatusCode is HttpStatusCode status)
        {
            var code = (int)status;
            var category = status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => TorrentAddError.Authentication,
                HttpStatusCode.NotFound => TorrentAddError.InvalidEndpoint,
                _ => TorrentAddError.Http,
            };
            return new TorrentDiagnostic(category, stage, $"http-{code}", "The server returned an HTTP error.", code);
        }
        return ClassifyTransport(error, stage, requestUri: null);
    }

    private static (TorrentAddError Error, string Message) MapFormatReason(string code)
    {
        if (code is "depth-exceeded" or "node-limit-exceeded" or "string-length-overflow" or "torrent-too-large")
            return (TorrentAddError.ResourceLimit, "The torrent file exceeds the validation size or complexity limit.");
        if (code.StartsWith("v2-or-hybrid", StringComparison.Ordinal) || code is "meta-version-invalid")
            return (TorrentAddError.Unsupported, "Unsupported torrent metadata. BitTorrent v2 and hybrid torrents are not supported.");
        if (code is "empty-bencode" or "empty-torrent" or "trailing-bytes" or "unexpected-eof"
            or "invalid-token" or "integer-empty" or "integer-unterminated" or "integer-leading-zero"
            or "integer-negative-zero" or "integer-overflow" or "string-length-invalid"
            or "string-length-leading-zero" or "string-truncated" or "list-unterminated"
            or "dict-unterminated" or "dict-key-not-string" or "duplicate-dict-key"
            or "unsorted-dict-key" or "root-not-dict")
            return (TorrentAddError.MalformedBencode, "The server did not return a valid torrent file. The bencode data is malformed.");
        return (TorrentAddError.InvalidMetadata, "The server did not return a valid torrent file. The torrent metadata is invalid.");
    }
}
