using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BuildBot.Discord.Tests.Services;
using FunFair.Test.Common;
using Polly;
using Xunit;

namespace BuildBot.Discord.Tests;

public sealed class PolicyHandlerTests : TestBase
{
    private static readonly Uri RequestUri = new("https://example.com/");

    [Fact]
    public async Task SendAsync_WhenRetried_DisposesPreviousResponseOnly()
    {
        using TrackingContent firstContent = new();
        using TrackingContent secondContent = new();
        using TestHttpMessageHandler inner = new(
            () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = firstContent },
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = secondContent }
        );
        IAsyncPolicy<HttpResponseMessage> policy = Policy<HttpResponseMessage>
            .HandleResult(static response => response.StatusCode == HttpStatusCode.ServiceUnavailable)
            .RetryAsync(retryCount: 1);

        using PolicyHandler handler = new(policy) { InnerHandler = inner };
        using HttpMessageInvoker invoker = new(handler: handler, disposeHandler: false);
        using HttpRequestMessage request = new(method: HttpMethod.Get, requestUri: RequestUri);

        using HttpResponseMessage response = await invoker.SendAsync(
            request: request,
            cancellationToken: this.CancellationToken()
        );

        Assert.Equal(expected: HttpStatusCode.OK, actual: response.StatusCode);
        Assert.Equal(expected: 2, actual: inner.Requests.Count);
        Assert.True(condition: firstContent.IsDisposed, userMessage: "The retried response should be disposed");
        Assert.False(condition: secondContent.IsDisposed, userMessage: "The returned response must not be disposed");
    }

    private sealed class TrackingContent : HttpContent
    {
        public bool IsDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;

            return true;
        }

        protected override void Dispose(bool disposing)
        {
            this.IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
