using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BuildBot.CloudFormation.Tests;

internal sealed class SequenceHttpMessageHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<HttpStatusCode> _statusCodes;
    private int _requestCount;

    public SequenceHttpMessageHandler(params HttpStatusCode[] statusCodes)
    {
        this._statusCodes = new(statusCodes);
    }

    public int RequestCount => Volatile.Read(ref this._requestCount);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        Interlocked.Increment(ref this._requestCount);

        HttpStatusCode statusCode = this._statusCodes.TryDequeue(out HttpStatusCode next)
            ? next
            : HttpStatusCode.InternalServerError;

        return Task.FromResult(new HttpResponseMessage(statusCode));
    }
}
