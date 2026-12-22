using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using BuildBot.Discord.Services;
using BuildBot.Discord.Services.LoggingExtensions;
using BuildBot.ServiceModel.ComponentStatus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Timeout;

namespace BuildBot.Discord;

public static class DiscordSetup
{
    private const string WEBHOOK_URL_KEY = "Discord:WebhookUrl";
    private const int MAX_RETRIES = 3;
    private static readonly TimeSpan MaximumRetryAfterDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AttemptAllowance = TimeSpan.FromSeconds(30);

    // Held as a field so the delegate is created once, rather than via a lazily-cached method-group conversion.
    private static readonly Func<int, TimeSpan> ExponentialBackoff = CalculateRetryDelay;

    // Scheduling and logging overhead between attempts is not counted in the retry budget below.
    private static readonly TimeSpan WebhookTimeoutSlack = TimeSpan.FromSeconds(30);

    // HttpClient.Timeout wraps the whole policy pipeline, so it must cover every attempt and every wait between them,
    // with slack so it cannot cancel the final attempt when every earlier attempt and wait used its full allowance.
    public static readonly TimeSpan WebhookTimeout =
        MaximumRetryAfterDelay * MAX_RETRIES + AttemptAllowance * (MAX_RETRIES + 1) + WebhookTimeoutSlack;

    public static IServiceCollection AddDiscord(this IServiceCollection services, IConfiguration configuration)
    {
        return services.AddDiscord(DiscordBotConfiguration.FromWebhookUrl(configuration[WEBHOOK_URL_KEY]));
    }

    public static IServiceCollection AddDiscord(this IServiceCollection services, DiscordBotConfiguration discordConfig)
    {
        services.TryAddSingleton(TimeProvider.System);

        return services
            .AddSingleton(discordConfig)
            .AddSingleton<IDiscordWebhookClient, DiscordWebhookClient>()
            .AddSingleton<DiscordBot>()
            .AddSingleton<IDiscordBot>(s => s.GetRequiredService<DiscordBot>())
            .AddSingleton<IComponentStatus>(s => s.GetRequiredService<DiscordBot>())
            .AddHostedService<DiscordMessageSender>()
            .AddSingleton(typeof(IMessageChannel<>), typeof(MessageChannel<>))
            .AddDiscordWebhookHttpClient();
    }

    public static TimeSpan CalculateRetryDelay(int attempt)
    {
        return TimeSpan.FromSeconds(Math.Pow(x: 2, y: attempt));
    }

    public static TimeSpan CalculateRetryDelay(int attempt, HttpResponseMessage? response, in DateTimeOffset now)
    {
        return CalculateRetryDelay(attempt: attempt, response: response, now: now, backoff: ExponentialBackoff);
    }

    private static TimeSpan CalculateRetryDelay(
        int attempt,
        HttpResponseMessage? response,
        in DateTimeOffset now,
        Func<int, TimeSpan> backoff
    )
    {
        TimeSpan? retryAfter = GetRetryAfter(retryAfter: response?.Headers.RetryAfter, now: now);

        if (retryAfter is null)
        {
            return backoff(attempt);
        }

        return retryAfter.Value < TimeSpan.Zero ? TimeSpan.Zero : retryAfter.Value;
    }

    public static bool ShouldRetry(HttpResponseMessage response, in DateTimeOffset now)
    {
        if (!IsTransientFailure(response.StatusCode))
        {
            return false;
        }

        // A server asking for a longer wait than we are prepared to give is not retried; the response is returned as-is.
        TimeSpan? retryAfter = GetRetryAfter(retryAfter: response.Headers.RetryAfter, now: now);

        return retryAfter is null || retryAfter.Value <= MaximumRetryAfterDelay;
    }

    // Only codes that can succeed on a later attempt; permanent server failures such as 501 or 505 fail immediately
    // rather than holding up the queue through every backoff wait.
    private static bool IsTransientFailure(HttpStatusCode statusCode)
    {
        return statusCode
            is HttpStatusCode.RequestTimeout
                or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;
    }

    private static TimeSpan? GetRetryAfter(RetryConditionHeaderValue? retryAfter, in DateTimeOffset now)
    {
        if (retryAfter is null)
        {
            return null;
        }

        // The header always carries exactly one of a delta or a date.
        return retryAfter.Delta ?? retryAfter.Date.GetValueOrDefault(now) - now;
    }

    public static ResiliencePipelineBuilder<HttpResponseMessage> AddWebhookResilience(
        this ResiliencePipelineBuilder<HttpResponseMessage> builder,
        TimeProvider timeProvider,
        in TimeSpan attemptTimeout,
        Func<int, TimeSpan> backoff,
        ILogger<DiscordWebhookClient> logger
    )
    {
        // Polly numbers the first retry as attempt 0; the delays and logs count it as attempt 1.
        HttpRetryStrategyOptions retry = new()
        {
            MaxRetryAttempts = MAX_RETRIES,
            ShouldHandle = args =>
                ValueTask.FromResult(ShouldHandle(outcome: args.Outcome, now: timeProvider.GetUtcNow())),
            DelayGenerator = args =>
                ValueTask.FromResult<TimeSpan?>(
                    CalculateRetryDelay(
                        attempt: args.AttemptNumber + 1,
                        response: args.Outcome.Result,
                        now: timeProvider.GetUtcNow(),
                        backoff: backoff
                    )
                ),
            OnRetry = args =>
                LogRetryAsync(
                    outcome: args.Outcome,
                    attempt: args.AttemptNumber + 1,
                    delay: args.RetryDelay,
                    logger: logger
                ),
        };

        // The timeout sits inside the retry, so one stalled attempt is retried rather than consuming the whole
        // HttpClient.Timeout; the caller's own cancellation still surfaces as cancellation.
        return builder.AddRetry(retry).AddTimeout(attemptTimeout);
    }

    private static bool ShouldHandle(in Outcome<HttpResponseMessage> outcome, in DateTimeOffset now)
    {
        if (outcome.Exception is not null)
        {
            return outcome.Exception is HttpRequestException or TimeoutRejectedException;
        }

        return outcome.Result is not null && ShouldRetry(response: outcome.Result, now: now);
    }

    private static ValueTask LogRetryAsync(
        in Outcome<HttpResponseMessage> outcome,
        int attempt,
        in TimeSpan delay,
        ILogger<DiscordWebhookClient> logger
    )
    {
        if (outcome.Exception is not null)
        {
            logger.LogRetryingAfterException(
                attempt: attempt,
                exceptionType: outcome.Exception.GetType().Name,
                delay: delay
            );

            return ValueTask.CompletedTask;
        }

        if (outcome.Result is not null)
        {
            logger.LogRetryingAfterStatusCode(attempt: attempt, statusCode: outcome.Result.StatusCode, delay: delay);
        }

        return ValueTask.CompletedTask;
    }

    private static IServiceCollection AddDiscordWebhookHttpClient(this IServiceCollection services)
    {
        // The webhook URL embeds its token, so the default request logging (which writes the URL) is removed.
        return services
            .AddHttpClient(DiscordWebhookClient.HttpClientName)
            .RemoveAllLoggers()
            .ConfigureHttpClient(static client => client.Timeout = WebhookTimeout)
            .AddResilienceHandler(pipelineName: "discord-webhook", configure: static (builder, context) =>
            {
                // Polly's telemetry logs each failure's exception message, which can carry the webhook URL and
                // its token; the bot's own retry warnings log only the exception type.
                builder.TelemetryListener = null;
                builder.AddWebhookResilience(
                    timeProvider: context.ServiceProvider.GetRequiredService<TimeProvider>(),
                    attemptTimeout: AttemptAllowance,
                    backoff: ExponentialBackoff,
                    logger: context.ServiceProvider.GetRequiredService<ILogger<DiscordWebhookClient>>()
                );
            })
            .Services;
    }
}
