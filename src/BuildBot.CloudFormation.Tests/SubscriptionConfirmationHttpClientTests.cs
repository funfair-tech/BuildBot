using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BuildBot.CloudFormation.Configuration;
using BuildBot.CloudFormation.Publishers;
using FunFair.Test.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BuildBot.CloudFormation.Tests;

public sealed class SubscriptionConfirmationHttpClientTests : TestBase
{
    private static readonly Uri RequestUri = new("https://sns.eu-west-1.amazonaws.com/confirm");

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK, 2)]
    [InlineData(HttpStatusCode.RequestTimeout, HttpStatusCode.OK, 2)]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound, 1)]
    public async Task RetriesOnlyTransientFailuresAsync(
        HttpStatusCode firstStatus,
        HttpStatusCode expectedStatus,
        int expectedRequests
    )
    {
        using (SequencedHttpMessageHandler primary = new(firstStatus, HttpStatusCode.OK))
        {
            IServiceCollection services = new ServiceCollection().AddCloudFormation(
                new SnsNotificationOptions(
                    TopicArn: "arn:aws:sns:eu-west-1:123456789012:test-topic",
                    Region: "eu-west-1",
                    AccessKey: "AKIAIOSFODNN7EXAMPLE",
                    SecretKey: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"
                )
            );
            services
                .AddHttpClient(nameof(CloudFormationSubscriptionConfirmationNotificationHandler))
                .ConfigurePrimaryHttpMessageHandler(() => primary);

            await using (ServiceProvider serviceProvider = services.BuildServiceProvider())
            {
                HttpClient client = serviceProvider
                    .GetRequiredService<IHttpClientFactory>()
                    .CreateClient(nameof(CloudFormationSubscriptionConfirmationNotificationHandler));

                using (
                    HttpResponseMessage response = await client.GetAsync(
                        requestUri: RequestUri,
                        cancellationToken: this.CancellationToken()
                    )
                )
                {
                    Assert.Equal(expected: expectedStatus, actual: response.StatusCode);
                }
            }

            Assert.Equal(expected: expectedRequests, actual: primary.RequestCount);
        }
    }

    private sealed class SequencedHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpStatusCode> _statuses;

        public SequencedHttpMessageHandler(params HttpStatusCode[] statuses)
        {
            this._statuses = new(statuses);
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            ++this.RequestCount;

            return Task.FromResult(new HttpResponseMessage(this._statuses.Dequeue()));
        }
    }
}
