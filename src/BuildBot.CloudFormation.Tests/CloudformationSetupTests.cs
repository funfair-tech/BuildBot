using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BuildBot.CloudFormation.Configuration;
using BuildBot.CloudFormation.Publishers;
using FunFair.Test.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Retry;
using Xunit;

namespace BuildBot.CloudFormation.Tests;

public sealed class CloudformationSetupTests : TestBase
{
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.HttpVersionNotSupported, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData((HttpStatusCode)499, false)]
    public static void IsTransientHttpError_ReturnsExpectedDecision(HttpStatusCode statusCode, bool expected)
    {
        using HttpResponseMessage response = new(statusCode);

        Assert.Equal(expected: expected, actual: CloudformationSetup.IsTransientHttpError(response));
    }

    [Fact]
    public void CalculateRetryDelay_WithFirstAttempt_ReturnsZero()
    {
        TimeSpan result = CloudformationSetup.CalculateRetryDelay(attempts: 1);

        Assert.Equal(expected: TimeSpan.Zero, actual: result);
    }

    [Fact]
    public void CalculateRetryDelay_WithZeroAttempts_ReturnsZero()
    {
        TimeSpan result = CloudformationSetup.CalculateRetryDelay(attempts: 0);

        Assert.Equal(expected: TimeSpan.Zero, actual: result);
    }

    [Fact]
    public void CalculateRetryDelay_WithSecondAttempt_ReturnsExponentialDelay()
    {
        TimeSpan result = CloudformationSetup.CalculateRetryDelay(attempts: 2);

        Assert.Equal(expected: TimeSpan.FromSeconds(4), actual: result);
    }

    [Fact]
    public void CreateRetryOptions_RetriesThreeTimes()
    {
        HttpRetryStrategyOptions options = CloudformationSetup.CreateRetryOptions();

        Assert.Equal(expected: 3, actual: options.MaxRetryAttempts);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.OK, false)]
    public static async Task ShouldHandle_ForResponse_ReturnsExpectedDecisionAsync(
        HttpStatusCode statusCode,
        bool expected
    )
    {
        using HttpResponseMessage response = new(statusCode);

        bool actual = await ShouldHandleAsync(Outcome.FromResult(response));

        Assert.Equal(expected: expected, actual: actual);
    }

    [Fact]
    public async Task ShouldHandle_ForHttpRequestException_Retries()
    {
        bool actual = await ShouldHandleAsync(
            Outcome.FromException<HttpResponseMessage>(new HttpRequestException("network failure"))
        );

        Assert.True(condition: actual, userMessage: "A network failure should be retried");
    }

    [Fact]
    public async Task ShouldHandle_ForOtherException_DoesNotRetry()
    {
        bool actual = await ShouldHandleAsync(
            Outcome.FromException<HttpResponseMessage>(new InvalidOperationException("error"))
        );

        Assert.False(condition: actual, userMessage: "Only network failures should be retried");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 4)]
    [InlineData(2, 8)]
    public static async Task DelayGenerator_WithoutRetryAfter_UsesScheduleFromFirstRetryAsync(
        int pollyAttemptNumber,
        int expectedSeconds
    )
    {
        using HttpResponseMessage response = new(HttpStatusCode.InternalServerError);

        TimeSpan? actual = await GenerateDelayAsync(
            outcome: Outcome.FromResult(response),
            attemptNumber: pollyAttemptNumber
        );

        Assert.Equal(expected: TimeSpan.FromSeconds(expectedSeconds), actual: actual);
    }

    [Fact]
    public async Task DelayGenerator_WithRetryAfterHeader_ReturnsRetryAfterDuration()
    {
        using HttpResponseMessage response = new(HttpStatusCode.ServiceUnavailable);
        response.Headers.Add("Retry-After", "30");

        TimeSpan? actual = await GenerateDelayAsync(outcome: Outcome.FromResult(response), attemptNumber: 0);

        Assert.Equal(expected: TimeSpan.FromSeconds(30), actual: actual);
    }

    [Fact]
    public async Task DelayGenerator_WithException_UsesCalculatedDelay()
    {
        TimeSpan? actual = await GenerateDelayAsync(
            outcome: Outcome.FromException<HttpResponseMessage>(new HttpRequestException("network failure")),
            attemptNumber: 1
        );

        Assert.Equal(expected: TimeSpan.FromSeconds(4), actual: actual);
    }

    [Fact]
    public async Task SubscriptionConfirmationHttpClient_RetriesTransientFailure()
    {
        using SequenceHttpMessageHandler handler = new(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        ServiceCollection services = new();
        services
            .AddLogging()
            .AddCloudFormation(
                new SnsNotificationOptions(
                    TopicArn: "arn:aws:sns:eu-west-1:123456789012:topic",
                    Region: "eu-west-1",
                    AccessKey: "access",
                    SecretKey: "secret"
                )
            )
            .AddHttpClient(nameof(CloudFormationSubscriptionConfirmationNotificationHandler))
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        await using ServiceProvider serviceProvider = services.BuildServiceProvider();
        using HttpClient client = serviceProvider
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(nameof(CloudFormationSubscriptionConfirmationNotificationHandler));

        using HttpResponseMessage response = await client.GetAsync(
            requestUri: new Uri("https://example.com/confirm"),
            cancellationToken: this.CancellationToken()
        );

        Assert.Equal(expected: HttpStatusCode.OK, actual: response.StatusCode);
        Assert.Equal(expected: 2, actual: handler.RequestCount);
    }

    private static async ValueTask<bool> ShouldHandleAsync(Outcome<HttpResponseMessage> outcome)
    {
        HttpRetryStrategyOptions options = CloudformationSetup.CreateRetryOptions();
        ResilienceContext context = ResilienceContextPool.Shared.Get(TestContext.Current.CancellationToken);

        try
        {
            return await options.ShouldHandle(
                new RetryPredicateArguments<HttpResponseMessage>(context: context, outcome: outcome, attemptNumber: 0)
            );
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private static async ValueTask<TimeSpan?> GenerateDelayAsync(
        Outcome<HttpResponseMessage> outcome,
        int attemptNumber
    )
    {
        HttpRetryStrategyOptions options = CloudformationSetup.CreateRetryOptions();
        Func<RetryDelayGeneratorArguments<HttpResponseMessage>, ValueTask<TimeSpan?>> delayGenerator = Assert.IsType<
            Func<RetryDelayGeneratorArguments<HttpResponseMessage>, ValueTask<TimeSpan?>>
        >(options.DelayGenerator);
        ResilienceContext context = ResilienceContextPool.Shared.Get(TestContext.Current.CancellationToken);

        try
        {
            return await delayGenerator(
                new RetryDelayGeneratorArguments<HttpResponseMessage>(
                    context: context,
                    outcome: outcome,
                    attemptNumber: attemptNumber
                )
            );
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }
}
