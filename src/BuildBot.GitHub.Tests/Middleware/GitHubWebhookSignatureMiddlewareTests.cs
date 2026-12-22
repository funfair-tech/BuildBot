using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using BuildBot.GitHub.Helpers;
using BuildBot.GitHub.Middleware;
using FunFair.Test.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using NSubstitute.Core;
using Xunit;

namespace BuildBot.GitHub.Tests.Middleware;

public sealed class GitHubWebhookSignatureMiddlewareTests : TestBase
{
    private const string SIGNATURE_HEADER = "X-Hub-Signature-256";

    private const string REMOTE_IP_ADDRESS = "10.0.0.5";

    private const string CLIENT_IP_ADDRESS = "192.0.2.44";

    private const long GITHUB_PAYLOAD_LIMIT = 25L * 1024 * 1024;

    private readonly ILogger<GitHubWebhookSignatureMiddleware> _logger;

    private readonly List<byte[]> _bodiesSeenByNext = [];

    private readonly List<LoggedEntry> _loggedEntries = [];

    public GitHubWebhookSignatureMiddlewareTests()
    {
        this._logger = GetSubstitute<ILogger<GitHubWebhookSignatureMiddleware>>();
        this._logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);

        // The logging source generator reuses its state object and clears it once Log returns, so the values are
        // copied while the call is in progress.
        this._logger.When(static logger =>
                logger.Log(
                    logLevel: Arg.Any<LogLevel>(),
                    eventId: Arg.Any<EventId>(),
                    state: Arg.Any<Arg.AnyType>(),
                    exception: Arg.Any<Exception?>(),
                    formatter: Arg.Any<Func<Arg.AnyType, Exception?, string>>()
                )
            )
            .Do(call => this._loggedEntries.Add(LoggedEntry.From(call)));
    }

    [Fact]
    public async Task ValidSignatureCallsNextWithTheWholeBodyAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: CreateBody(),
            signature: GitHubWebhookTestVectors.ValidSignature
        );

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertNextReceivedPayload();
        Assert.Equal(expected: StatusCodes.Status200OK, actual: httpContext.Response.StatusCode);
    }

    [Fact]
    public async Task ValidSignatureWithUnseekableBodyCallsNextWithTheWholeBodyAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: new UnseekableReadStream(CreateBody()),
            signature: GitHubWebhookTestVectors.ValidSignature
        );

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertNextReceivedPayload();
    }

    [Theory]
    [InlineData(null, WebhookSignatureVerificationResult.MISSING_HEADER)]
    [InlineData("sha256=not-a-signature", WebhookSignatureVerificationResult.MALFORMED_HEADER)]
    [InlineData(GitHubWebhookTestVectors.MismatchedSignature, WebhookSignatureVerificationResult.SIGNATURE_MISMATCH)]
    public async Task InvalidSignatureReturnsUnauthorisedWithoutCallingNextAsync(
        string? signature,
        WebhookSignatureVerificationResult expectedReason
    )
    {
        DefaultHttpContext httpContext = CreateWebhookContext(body: CreateBody(), signature: signature);

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertUnauthorisedWithoutCallingNext(httpContext);
        this.AssertRejectionLogged(
            new(
                Path: string.Empty,
                Reason: expectedReason,
                Delivery: string.Empty,
                GitHubEvent: string.Empty,
                RemoteIpAddress: REMOTE_IP_ADDRESS,
                ForwardedFor: string.Empty,
                ClientIp: string.Empty
            )
        );
    }

    [Fact]
    public async Task MultipleSignatureHeadersReturnUnauthorisedWithoutCallingNextAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(body: CreateBody(), signature: null);
        httpContext.Request.Headers[SIGNATURE_HEADER] = new StringValues([
            GitHubWebhookTestVectors.ValidSignature,
            GitHubWebhookTestVectors.ValidSignature,
        ]);

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertUnauthorisedWithoutCallingNext(httpContext);
        this.AssertRejectionLogged(
            new(
                Path: string.Empty,
                Reason: WebhookSignatureVerificationResult.MULTIPLE_HEADERS,
                Delivery: string.Empty,
                GitHubEvent: string.Empty,
                RemoteIpAddress: REMOTE_IP_ADDRESS,
                ForwardedFor: string.Empty,
                ClientIp: string.Empty
            )
        );
    }

    [Fact]
    public async Task ContentLengthOverLimitReturnsPayloadTooLargeWithoutReadingBodyAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: CreateBody(),
            signature: GitHubWebhookTestVectors.ValidSignature
        );
        httpContext.Request.ContentLength = GITHUB_PAYLOAD_LIMIT + 1;

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertPayloadTooLargeWithoutCallingNext(httpContext);
    }

    [Fact]
    public async Task BodyWithoutContentLengthOverLimitReturnsPayloadTooLargeAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: new ZeroFilledReadStream(GITHUB_PAYLOAD_LIMIT + 1),
            signature: GitHubWebhookTestVectors.ValidSignature
        );

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertPayloadTooLargeWithoutCallingNext(httpContext);
    }

    [Fact]
    public async Task BodyReadFailureUnderLimitReturnsBadRequestAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: new FailingReadStream(),
            signature: GitHubWebhookTestVectors.ValidSignature
        );

        await this.InvokeAsync(httpContext: httpContext);

        Assert.Equal(expected: StatusCodes.Status400BadRequest, actual: httpContext.Response.StatusCode);
        Assert.Empty(this._bodiesSeenByNext);
        this.AssertRejectionLogged(
            new(
                Path: string.Empty,
                Reason: WebhookSignatureVerificationResult.BODY_READ_FAILED,
                Delivery: string.Empty,
                GitHubEvent: string.Empty,
                RemoteIpAddress: REMOTE_IP_ADDRESS,
                ForwardedFor: string.Empty,
                ClientIp: string.Empty
            )
        );
    }

    [Fact]
    public async Task BodyReadFailureAfterClientDisconnectIsNotReportedAsTooLargeAsync()
    {
        using CancellationTokenSource requestAborted = new();
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: new AbortingReadStream(requestAborted),
            signature: GitHubWebhookTestVectors.ValidSignature
        );
        httpContext.RequestAborted = requestAborted.Token;

        await Assert.ThrowsAsync<IOException>(() => this.InvokeAsync(httpContext: httpContext));

        Assert.Empty(this._bodiesSeenByNext);
    }

    [Fact]
    public async Task RejectionLogsRequestOriginAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: CreateBody(),
            signature: GitHubWebhookTestVectors.MismatchedSignature
        );
        httpContext.Request.Path = "/github";
        httpContext.Request.Headers["X-GitHub-Delivery"] = "72d3162e-cc78-11e3-81ab-4c9367dc0958";
        httpContext.Request.Headers["X-GitHub-Event"] = "push";
        httpContext.Request.Headers["X-Forwarded-For"] = "203.0.113.7, 198.51.100.2";
        httpContext.Request.Headers["X-Client-Ip"] = CLIENT_IP_ADDRESS;

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertUnauthorisedWithoutCallingNext(httpContext);
        this.AssertRejectionLogged(
            new(
                Path: "/github",
                Reason: WebhookSignatureVerificationResult.SIGNATURE_MISMATCH,
                Delivery: "72d3162e-cc78-11e3-81ab-4c9367dc0958",
                GitHubEvent: "push",
                RemoteIpAddress: REMOTE_IP_ADDRESS,
                ForwardedFor: "203.0.113.7, 198.51.100.2",
                ClientIp: CLIENT_IP_ADDRESS
            )
        );
    }

    [Fact]
    public async Task RejectionSanitisesClientSuppliedValuesAsync()
    {
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: CreateBody(),
            signature: GitHubWebhookTestVectors.MismatchedSignature
        );
        httpContext.Request.Path = "/github\r\nforged";
        httpContext.Request.Headers["X-GitHub-Delivery"] = "id\nGithub: forged line";
        httpContext.Request.Headers["X-GitHub-Event"] = new string('e', count: LogValueSanitiser.MAXIMUM_LENGTH + 1);
        httpContext.Request.Headers["X-Forwarded-For"] = "203.0.113.7\r\n";
        httpContext.Request.Headers["X-Client-Ip"] =
            CLIENT_IP_ADDRESS + "\r\n" + new string('c', count: LogValueSanitiser.MAXIMUM_LENGTH);

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertUnauthorisedWithoutCallingNext(httpContext);
        this.AssertRejectionLogged(
            new(
                Path: "/github??forged",
                Reason: WebhookSignatureVerificationResult.SIGNATURE_MISMATCH,
                Delivery: "id?Github: forged line",
                GitHubEvent: new string('e', count: LogValueSanitiser.MAXIMUM_LENGTH) + "...",
                RemoteIpAddress: REMOTE_IP_ADDRESS,
                ForwardedFor: "203.0.113.7??",
                ClientIp: CLIENT_IP_ADDRESS
                    + "??"
                    + new string('c', count: LogValueSanitiser.MAXIMUM_LENGTH - CLIENT_IP_ADDRESS.Length - 2)
                    + "..."
            )
        );
    }

    [Fact]
    [SuppressMessage(
        category: "FunFair.CodeAnalysis",
        checkId: "FFS0026",
        Justification = "The test sets the connection address the middleware logs."
    )]
    public async Task RejectionWithoutRemoteAddressLogsEmptyRemoteAddressAsync()
    {
        // DefaultHttpContext has no remote address, like a Unix socket or TestServer connection.
        DefaultHttpContext httpContext = CreateWebhookContext(
            body: CreateBody(),
            signature: GitHubWebhookTestVectors.MismatchedSignature
        );

        httpContext.Connection.RemoteIpAddress = null;

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertUnauthorisedWithoutCallingNext(httpContext);
        this.AssertRejectionLogged(
            new(
                Path: string.Empty,
                Reason: WebhookSignatureVerificationResult.SIGNATURE_MISMATCH,
                Delivery: string.Empty,
                GitHubEvent: string.Empty,
                RemoteIpAddress: string.Empty,
                ForwardedFor: string.Empty,
                ClientIp: string.Empty
            )
        );
    }

    [Fact]
    public async Task EndpointWithoutWebhookMetadataCallsNextWithoutSignatureAsync()
    {
        DefaultHttpContext httpContext = CreateHttpContext(body: CreateBody(), signature: null);
        httpContext.SetEndpoint(
            new Endpoint(requestDelegate: null, metadata: EndpointMetadataCollection.Empty, displayName: "other")
        );

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertNextReceivedPayload();
    }

    [Fact]
    public async Task RequestWithoutEndpointCallsNextWithoutSignatureAsync()
    {
        DefaultHttpContext httpContext = CreateHttpContext(body: CreateBody(), signature: null);

        await this.InvokeAsync(httpContext: httpContext);

        this.AssertNextReceivedPayload();
    }

    private static MemoryStream CreateBody()
    {
        return new(GitHubWebhookTestVectors.Payload.ToArray());
    }

    private static DefaultHttpContext CreateWebhookContext(Stream body, string? signature)
    {
        DefaultHttpContext httpContext = CreateHttpContext(body: body, signature: signature);
        httpContext.SetEndpoint(
            new Endpoint(
                requestDelegate: null,
                metadata: new EndpointMetadataCollection(new GitHubWebhookEndpointMetadata()),
                displayName: "webhook"
            )
        );

        return httpContext;
    }

    [SuppressMessage(
        category: "FunFair.CodeAnalysis",
        checkId: "FFS0026",
        Justification = "The test sets the connection address the middleware logs."
    )]
    private static DefaultHttpContext CreateHttpContext(Stream body, string? signature)
    {
        DefaultHttpContext httpContext = new();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse(REMOTE_IP_ADDRESS);
        httpContext.Request.Body = body;

        if (signature is not null)
        {
            httpContext.Request.Headers[SIGNATURE_HEADER] = signature;
        }

        return httpContext;
    }

    private Task InvokeAsync(HttpContext httpContext)
    {
        GitHubConfiguration configuration = new(GitHubWebhookTestVectors.Secret);
        GitHubWebhookSignatureMiddleware middleware = new(
            verifier: new WebhookSignatureVerifier(configuration),
            logger: this._logger
        );

        return middleware.InvokeAsync(context: httpContext, next: this.ReadBodyAsync);
    }

    private async Task ReadBodyAsync(HttpContext context)
    {
        await using MemoryStream copy = new();
        await context.Request.Body.CopyToAsync(destination: copy, cancellationToken: context.RequestAborted);
        this._bodiesSeenByNext.Add(copy.ToArray());
    }

    private void AssertNextReceivedPayload()
    {
        byte[] bodySeenByNext = Assert.Single(this._bodiesSeenByNext);
        Assert.Equal(expected: GitHubWebhookTestVectors.Payload.ToArray(), actual: bodySeenByNext);
    }

    private void AssertUnauthorisedWithoutCallingNext(HttpContext httpContext)
    {
        Assert.Equal(expected: StatusCodes.Status401Unauthorized, actual: httpContext.Response.StatusCode);
        Assert.Empty(this._bodiesSeenByNext);
    }

    private void AssertPayloadTooLargeWithoutCallingNext(HttpContext httpContext)
    {
        Assert.Equal(expected: StatusCodes.Status413PayloadTooLarge, actual: httpContext.Response.StatusCode);
        Assert.Empty(this._bodiesSeenByNext);
        this.AssertRejectionLogged(
            new(
                Path: string.Empty,
                Reason: WebhookSignatureVerificationResult.BODY_TOO_LARGE,
                Delivery: string.Empty,
                GitHubEvent: string.Empty,
                RemoteIpAddress: REMOTE_IP_ADDRESS,
                ForwardedFor: string.Empty,
                ClientIp: string.Empty
            )
        );
    }

    private void AssertRejectionLogged(in ExpectedRejection expected)
    {
        LoggedEntry logged = Assert.Single(this._loggedEntries);
        Assert.Equal(expected: LogLevel.Warning, actual: logged.Level);
        Dictionary<string, object?> values = Assert.IsType<Dictionary<string, object?>>(logged.Values);

        Assert.Equal(expected: expected.Path, actual: values["Path"]);
        Assert.Equal(expected: expected.Reason, actual: values["Reason"]);
        Assert.Equal(expected: expected.Delivery, actual: values["Delivery"]);
        Assert.Equal(expected: expected.GitHubEvent, actual: values["GitHubEvent"]);
        Assert.Equal(expected: expected.RemoteIpAddress, actual: values["RemoteIpAddress"]);
        Assert.Equal(expected: expected.ForwardedFor, actual: values["ForwardedFor"]);
        Assert.Equal(expected: expected.ClientIp, actual: values["ClientIp"]);
        Assert.DoesNotContain(collection: values.Values, filter: static value =>
            value is string text && text.Contains(value: "sha256=", comparisonType: StringComparison.Ordinal)
        );
    }

    [DebuggerDisplay("{Reason} {Path} {Delivery} {GitHubEvent} {RemoteIpAddress} {ForwardedFor} {ClientIp}")]
    private readonly record struct ExpectedRejection(
        string Path,
        WebhookSignatureVerificationResult Reason,
        string Delivery,
        string GitHubEvent,
        string RemoteIpAddress,
        string ForwardedFor,
        string ClientIp
    );

    [DebuggerDisplay("{Level}")]
    private readonly record struct LoggedEntry(LogLevel Level, Dictionary<string, object?>? Values)
    {
        public static LoggedEntry From(CallInfo call)
        {
            Dictionary<string, object?>? values = call.ArgAt<object?>(2)
                is IReadOnlyList<KeyValuePair<string, object?>> state
                ? state.ToDictionary(StringComparer.Ordinal)
                : null;

            return new(Level: call.ArgAt<LogLevel>(0), Values: values);
        }
    }
}
