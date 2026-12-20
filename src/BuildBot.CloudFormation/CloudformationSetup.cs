using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Amazon;
using Amazon.CloudFormation;
using Amazon.Runtime;
using BuildBot.CloudFormation.Configuration;
using BuildBot.CloudFormation.Publishers;
using BuildBot.CloudFormation.Services;
using BuildBot.Discord;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly;

namespace BuildBot.CloudFormation;

public static class CloudformationSetup
{
    private const int MAX_RETRIES = 3;
    private const string TOPIC_ARN_KEY = "CloudFormation:TopicArn";
    private const string REGION_KEY = "CloudFormation:Aws:Region";
    private const string ACCESS_KEY_ID_KEY = "CloudFormation:Aws:AccessKeyId";
    private const string SECRET_KEY_KEY = "CloudFormation:Aws:SecretKey";

    // Stateless, so one instance is shared by every handler the HttpClientFactory creates.
    private static readonly IAsyncPolicy<HttpResponseMessage> TransientRetryPolicy = Policy<HttpResponseMessage>
        .Handle<HttpRequestException>()
        .OrResult(IsTransientHttpError)
        .WaitAndRetryAsync(retryCount: MAX_RETRIES, sleepDurationProvider: HandleRetry, onRetryAsync: OnRetryAsync);

    public static IServiceCollection AddCloudFormation(this IServiceCollection services, IConfiguration configuration)
    {
        return services.AddCloudFormation(
            new SnsNotificationOptions(
                TopicArn: configuration[TOPIC_ARN_KEY] ?? string.Empty,
                Region: configuration[REGION_KEY] ?? string.Empty,
                AccessKey: configuration[ACCESS_KEY_ID_KEY] ?? string.Empty,
                SecretKey: configuration[SECRET_KEY_KEY] ?? string.Empty
            )
        );
    }

    public static IServiceCollection AddCloudFormation(
        this IServiceCollection services,
        in SnsNotificationOptions snsConfiguration
    )
    {
        RegionEndpoint endpoint = RegionEndpoint.GetBySystemName(snsConfiguration.Region);
        BasicAWSCredentials credentials = new(
            accessKey: snsConfiguration.AccessKey,
            secretKey: snsConfiguration.SecretKey
        );

        return services
            .AddSingleton(typeof(SnsNotificationOptions), implementationInstance: snsConfiguration)
            .AddSingleton<IAmazonCloudFormation>(_ => new AmazonCloudFormationClient(
                credentials: credentials,
                region: endpoint
            ))
            .AddSingleton<IAwsCloudFormation, AwsCloudFormation>()
            .AddSingleton<ICloudFormationSnsPropertiesParser, CloudFormationSnsPropertiesParser>()
            .AddSingleton<ICloudFormationDeploymentExtractor, CloudFormationDeploymentExtractor>()
            .AddSubscriptionConfirmationHttpClient();
    }

    private static IServiceCollection AddSubscriptionConfirmationHttpClient(this IServiceCollection services)
    {
        return services
            .AddHttpClient(nameof(CloudFormationSubscriptionConfirmationNotificationHandler))
            .AddHttpMessageHandler(static () => new PolicyHandler(TransientRetryPolicy))
            .Services;
    }

    // Network failures, 5xx and 408: the same set Microsoft.Extensions.Http.Polly's HandleTransientHttpError covered.
    public static bool IsTransientHttpError(HttpResponseMessage response)
    {
        return (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
    }

    public static Task OnRetryAsync(
        DelegateResult<HttpResponseMessage> delegateResult,
        TimeSpan timeSpan,
        int i,
        Context context
    )
    {
        return Task.CompletedTask;
    }

    public static TimeSpan HandleRetry(int retryCount, DelegateResult<HttpResponseMessage> response, Context context)
    {
        if (
            response.Result is not null
            && response.Result.Headers.TryGetValues(name: "Retry-After", out IEnumerable<string>? result)
            && int.TryParse(
                result.First(),
                style: NumberStyles.Integer,
                provider: CultureInfo.InvariantCulture,
                out int seconds
            )
        )
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return CalculateRetryDelay(retryCount);
    }

    public static TimeSpan CalculateRetryDelay(int attempts)
    {
        return attempts <= 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Pow(x: 2, y: attempts));
    }
}
