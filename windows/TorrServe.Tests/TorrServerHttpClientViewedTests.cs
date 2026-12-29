using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class TorrServerHttpClientViewedTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _body;

        public StubHandler(string body) => _body = body;

        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task GetViewedFilesAsync_PostsListForHash_AndParsesSnakeCase()
    {
        var handler = new StubHandler("[{\"hash\":\"ABC\",\"file_index\":2,\"timecode\":12.5}]");
        var client = new TorrServerHttpClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8090/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan });

        var viewed = await client.GetViewedFilesAsync("ABC");

        Assert.Single(viewed);
        Assert.Equal("ABC", viewed[0].Hash);
        Assert.Equal(2, viewed[0].FileIndex);
        Assert.Equal(12.5, viewed[0].Timecode);
        Assert.Equal("/viewed", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.NotNull(handler.LastBody);
        Assert.Contains("\"action\":\"list\"", handler.LastBody);
        Assert.Contains("\"hash\":\"ABC\"", handler.LastBody);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    public async Task GetViewedFilesAsync_EmptyResponse_ReturnsEmptyList(string body)
    {
        var handler = new StubHandler(body);
        var client = new TorrServerHttpClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8090/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan });

        var viewed = await client.GetViewedFilesAsync("ABC");

        Assert.Empty(viewed);
    }
}
