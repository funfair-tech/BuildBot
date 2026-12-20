using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Polly;

namespace BuildBot.Discord;

// Runs each request through a Polly policy; replaces Microsoft.Extensions.Http.Polly's PolicyHttpMessageHandler,
// whose package depends on Polly.Extensions.Http.
public sealed class PolicyHandler : DelegatingHandler
{
    private readonly IAsyncPolicy<HttpResponseMessage> _policy;

    public PolicyHandler(IAsyncPolicy<HttpResponseMessage> policy)
    {
        this._policy = policy;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        HttpResponseMessage? previous = null;

        return this._policy.ExecuteAsync(
            action: async policyCancellationToken =>
            {
                // A retry discards the previous attempt's response, so release its connection before sending again.
                previous?.Dispose();
                previous = null;

                HttpResponseMessage response = await base.SendAsync(
                    request: request,
                    cancellationToken: policyCancellationToken
                );
                previous = response;

                return response;
            },
            cancellationToken: cancellationToken
        );
    }
}
