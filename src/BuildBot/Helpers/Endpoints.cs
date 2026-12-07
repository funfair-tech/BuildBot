using BuildBot.CloudFormation;
using BuildBot.GitHub;
using BuildBot.Health;
using BuildBot.Watchtower;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace BuildBot.Helpers;

internal static partial class Endpoints
{
    public static WebApplication ConfigureEndpoints(this WebApplication app)
    {
        return app.UseForwardedFor()
            .MapStatusEndpoints()
            .MapCloudFormationEndpoints()
            .MapGitHubEndpoints()
            .MapWatchtowerEndpoints();
    }

    private static WebApplication UseForwardedFor(this WebApplication app)
    {
        // Only proxies in ForwardedHeadersOptions' known list (loopback by default) can replace the connection address.
        app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor });

        return app;
    }
}
