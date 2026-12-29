using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using TorrServe.Core.Services.BackendLog;
using Xunit;

namespace TorrServe.Tests;

public sealed class TorrentAddDiagnosticsTests
{
    [Fact]
    public void ErrorCode_MapsEveryCategoryToDistinctCode()
    {
        var values = Enum.GetValues<TorrentAddError>();
        var codes = values.Select(TorrentAddDiagnostics.ErrorCode).ToArray();

        Assert.Equal(values.Length, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.False(string.IsNullOrWhiteSpace(code)));
        Assert.Equal("origin-policy", TorrentAddDiagnostics.ErrorCode(TorrentAddError.OriginPolicy));
        Assert.Equal("malformed-bencode", TorrentAddDiagnostics.ErrorCode(TorrentAddError.MalformedBencode));
        Assert.Equal("cancellation", TorrentAddDiagnostics.ErrorCode(TorrentAddError.Cancelled));
    }

    [Fact]
    public void Classify_Cancellation_IsNotAServerError()
    {
        var diagnostic = TorrentAddDiagnostics.Classify(new OperationCanceledException(), TorrentAddStage.Download);

        Assert.Equal(TorrentAddError.Cancelled, diagnostic.Error);
        Assert.Equal(TorrentAddStage.Download, diagnostic.Stage);
        Assert.Equal("cancelled", diagnostic.Code);
    }

    [Fact]
    public void Classify_HttpStatus_MapsByStatusCodeNotMessageText()
    {
        // The message deliberately claims "Invalid API Key" for non-auth codes.
        Assert.Equal(TorrentAddError.Authentication, TorrentAddDiagnostics.Classify(
            new HttpRequestException("Invalid API Key", null, HttpStatusCode.Unauthorized)).Error);
        Assert.Equal(TorrentAddError.Authentication, TorrentAddDiagnostics.Classify(
            new HttpRequestException("ok", null, HttpStatusCode.Forbidden)).Error);
        Assert.Equal(TorrentAddError.InvalidEndpoint, TorrentAddDiagnostics.Classify(
            new HttpRequestException("Authentication required", null, HttpStatusCode.NotFound)).Error);
        Assert.Equal(TorrentAddError.Http, TorrentAddDiagnostics.Classify(
            new HttpRequestException("Authentication required", null, HttpStatusCode.TooManyRequests)).Error);
        var serverError = TorrentAddDiagnostics.Classify(new HttpRequestException("ok", null, HttpStatusCode.InternalServerError));
        Assert.Equal(TorrentAddError.Http, serverError.Error);
        Assert.Equal(500, serverError.HttpStatus);
        Assert.Equal("http-500", serverError.Code);
    }

    [Fact]
    public void Classify_TransportErrors_UseExceptionTypesAndSocketCodes()
    {
        // Misleading message text must not change the category.
        var dns = TorrentAddDiagnostics.Classify(new HttpRequestException(
            "Authentication required", new SocketException((int)SocketError.HostNotFound)));
        Assert.Equal(TorrentAddError.Dns, dns.Error);
        Assert.Contains("Host unreachable", dns.Message, StringComparison.Ordinal);

        var connect = TorrentAddDiagnostics.Classify(new HttpRequestException(
            "Invalid API Key", new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal(TorrentAddError.Connect, connect.Error);
        Assert.Equal("connect", connect.Code);

        var tls = TorrentAddDiagnostics.Classify(new HttpRequestException(
            "No such host", new AuthenticationException("certificate")));
        Assert.Equal(TorrentAddError.Connect, tls.Error);
        Assert.Equal("tls", tls.Code);

        var timeout = TorrentAddDiagnostics.Classify(new HttpRequestException("ok", new TimeoutException()));
        Assert.Equal(TorrentAddError.Timeout, timeout.Error);
    }

    [Fact]
    public void GetTorrentAddDiagnostic_PrefersAttachedDiagnostic_OverClassification()
    {
        var expected = new TorrentDiagnostic(
            TorrentAddError.OriginPolicy, TorrentAddStage.Download, "cross-origin-download", "blocked");
        var exception = TorrentAddDiagnostics.InvalidData(expected);

        Assert.True(TorrentAddDiagnostics.TryGet(exception, out var attached));
        Assert.Same(expected, attached);
        Assert.Same(expected, TorrentAddDiagnostics.GetTorrentAddDiagnostic(exception, TorrentAddStage.Add));
        Assert.Equal("stage=download error=origin-policy code=cross-origin-download", expected.Describe());
    }

    [Fact]
    public void RedactSecrets_RemovesUserInfoQuerySecretsMagnetsAndLongHex()
    {
        var text = "GET https://user:pass@example.test/dl?jackett_apikey=secret123&token=abc "
            + "apikey=urlsec magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567 "
            + "Authorization: Bearer abcdef123456 sha256 0123456789abcdef0123456789abcdef";

        var redacted = TorrentAddDiagnostics.RedactSecrets(text);

        Assert.DoesNotContain("user:pass", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pass@", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret123", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("urlsec", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abcdef123456", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("btih", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("***@", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeForLog_IsSingleLineAndBounded()
    {
        var diagnostic = new TorrentDiagnostic(
            TorrentAddError.Http, TorrentAddStage.Request, "server-error",
            "line1\r\nline2 " + new string('x', 1000));

        var line = diagnostic.DescribeForLog();

        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.True(line.Length < 400, $"line was {line.Length} chars");
        Assert.Contains("stage=request error=http code=server-error", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JackettClient_LogsSanitizedDiagnosticWithoutSecrets()
    {
        const string key = "secret123";
        var logger = new CapturingLogger();
        var handler = new StepHandler(HttpStatusCode.NotFound)
            .Then(Json(HttpStatusCode.OK,
                "{\"error\":\"bad key " + key + " https://user:pass@example.test/p?jackett_apikey=" + key + "\"}"));
        var config = new TorrServe.Core.Models.JackettConfiguration(
            "https://example.test", key, AllowUnauthenticated: false, AllowHttp: false);
        var client = new JackettClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, logger);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckAsync(config));

        Assert.True(TorrentAddDiagnostics.TryGet(error, out var diagnostic));
        Assert.Equal(TorrentAddStage.Request, diagnostic.Stage);
        Assert.NotEmpty(logger.Entries);
        foreach (var entry in logger.Entries)
        {
            Assert.DoesNotContain(key, entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("user:pass", entry, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stage=request", entry, StringComparison.Ordinal);
            Assert.Contains("error=", entry, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(key, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(key, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TorrServerHttpClient_UploadHttpError_HasUploadStageTypedDiagnosticAndSanitizesBody()
    {
        const string responseBody = "upload failed secret=topsecret";
        var handler = new StepHandler(HttpStatusCode.InternalServerError, responseBody);
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:8090/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        var client = new TorrServerHttpClient(httpClient);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        using var upload = new System.IO.MemoryStream(fixture.TorrentBytes);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.UploadTorrentAsync(upload, "single.torrent"));

        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
        Assert.True(TorrentAddDiagnostics.TryGet(error, out var diagnostic));
        Assert.Equal(TorrentAddStage.Upload, diagnostic.Stage);
        Assert.Equal(TorrentAddError.Http, diagnostic.Error);
        Assert.Equal(500, diagnostic.HttpStatus);
        Assert.DoesNotContain("topsecret", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TorrServerHttpClient_UploadTransportAndInvalidJson_KeepUploadStageDiagnostics()
    {
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var transportHandler = new StepHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "Connection refused", new SocketException((int)SocketError.ConnectionRefused))));
        using (var transportHttp = new HttpClient(transportHandler)
               {
                   BaseAddress = new Uri("http://127.0.0.1:8090/"),
                   Timeout = Timeout.InfiniteTimeSpan
               })
        {
            var transportClient = new TorrServerHttpClient(transportHttp);
            using var upload = new System.IO.MemoryStream(fixture.TorrentBytes);
            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                transportClient.UploadTorrentAsync(upload, "single.torrent"));
            Assert.True(TorrentAddDiagnostics.TryGet(error, out var diagnostic));
            Assert.Equal(TorrentAddStage.Upload, diagnostic.Stage);
            Assert.Equal(TorrentAddError.Connect, diagnostic.Error);
        }

        var invalidJsonHandler = new StepHandler(HttpStatusCode.OK, "not-json");
        using (var jsonHttp = new HttpClient(invalidJsonHandler)
               {
                   BaseAddress = new Uri("http://127.0.0.1:8090/"),
                   Timeout = Timeout.InfiniteTimeSpan
               })
        {
            var jsonClient = new TorrServerHttpClient(jsonHttp);
            using var upload = new System.IO.MemoryStream(fixture.TorrentBytes);
            var error = await Assert.ThrowsAsync<System.IO.InvalidDataException>(() =>
                jsonClient.UploadTorrentAsync(upload, "single.torrent"));
            Assert.True(TorrentAddDiagnostics.TryGet(error, out var diagnostic));
            Assert.Equal(TorrentAddStage.Upload, diagnostic.Stage);
            Assert.Equal("invalid-upload-response", diagnostic.Code);
        }
    }

    [Fact]
    public async Task TorrServerHttpClient_UploadCancellation_PropagatesWithoutBecomingServerError()
    {
        var handler = new StepHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:8090/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        var client = new TorrServerHttpClient(httpClient);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        using var upload = new System.IO.MemoryStream(fixture.TorrentBytes);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadTorrentAsync(upload, "single.torrent", cancellationToken: cts.Token));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class CapturingLogger : IBackendLogger
    {
        public List<string> Entries { get; } = new();
        public bool IsEnabled(BackendLogLevel level) => true;
        public void Log(BackendLogLevel level, string category, string message, Exception? exception = null)
            => Entries.Add($"[{level}] {category}: {message}");
        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StepHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _steps = new();

        public StepHandler(HttpStatusCode status, string? body = null)
            => _steps.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body ?? string.Empty, Encoding.UTF8, "application/json")
            }));

        public StepHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> step)
            => _steps.Enqueue(step);

        public StepHandler Then(HttpResponseMessage response)
        {
            _steps.Enqueue((_, _) => Task.FromResult(response));
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_steps.Count == 0) throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
            return _steps.Dequeue()(request, cancellationToken);
        }
    }
}
