using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BuildBot.Helpers;
using BuildBot.Json;
using FunFair.Test.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BuildBot.Tests;

[Collection(ThreadPoolCollection.NAME)]
public sealed class ServerStartupTests : TestBase
{
    [Theory]
    [InlineData(0, 0, 1, 1, 1)]
    [InlineData(0, 2, 1, 1, 2)]
    [InlineData(2, 0, 1, 2, 1)]
    [InlineData(2, 2, 1, 2, 2)]
    public static void RaisesOnlyTheThreadPoolMinimumsBelowTheTarget(
        int workerOffset,
        int completionPortOffset,
        int targetOffset,
        int expectedWorkerOffset,
        int expectedCompletionPortOffset
    )
    {
        ThreadPool.GetMinThreads(out int originalWorker, out int originalCompletionPort);

        // Offsets keep every value above the server's own minimum so a server started by another test cannot change them.
        int baseline = Math.Max(val1: Math.Max(val1: originalWorker, val2: originalCompletionPort), val2: 32);

        try
        {
            Assert.True(
                ThreadPool.SetMinThreads(
                    workerThreads: baseline + workerOffset,
                    completionPortThreads: baseline + completionPortOffset
                ),
                userMessage: "Could not set the thread pool minimums"
            );

            ServerStartup.SetThreads(baseline + targetOffset);

            ThreadPool.GetMinThreads(out int worker, out int completionPort);
            Assert.Equal(expected: baseline + expectedWorkerOffset, actual: worker);
            Assert.Equal(expected: baseline + expectedCompletionPortOffset, actual: completionPort);
        }
        finally
        {
            ThreadPool.SetMinThreads(workerThreads: originalWorker, completionPortThreads: originalCompletionPort);
        }
    }

    [Fact]
    public async Task UsesTheApplicationSerializationContextForHttpJsonAsync()
    {
        using (TestConfigFolder configFolder = new())
        {
            await configFolder.WriteAppSettingsAsync(
                discordWebhookUrl: TestConfigFolder.DISCORD_WEBHOOK_URL,
                cancellationToken: this.CancellationToken()
            );

            await using (WebApplication app = ServerStartup.CreateApp(args: [], configPath: configFolder.FullName))
            {
                JsonOptions options = app.Services.GetRequiredService<IOptions<JsonOptions>>().Value;

                Assert.Same(
                    expected: AppSerializationContext.Default,
                    actual: options.SerializerOptions.TypeInfoResolverChain[0]
                );
            }
        }
    }

    [Fact]
    public void ShippedAppSettingsSuppressAspNetCoreInformationOnly()
    {
        string settings = Path.Combine(path1: AppContext.BaseDirectory, path2: "appsettings.json");
        IConfigurationRoot config = new ConfigurationBuilder().AddJsonFile(path: settings, optional: false).Build();

        List<LogEvent> events = [];

        using (
            Logger logger = new LoggerConfiguration()
                .ApplyLogLevels(config)
                .WriteTo.Sink(new CapturingSink(events))
                .CreateLogger()
        )
        {
            logger
                .ForContext(propertyName: "SourceContext", value: "Microsoft.AspNetCore.Routing.EndpointMiddleware")
                .Information("Request starting");
            logger
                .ForContext(propertyName: "SourceContext", value: "Microsoft.AspNetCore.Routing.EndpointMiddleware")
                .Warning("Aspnet warning");
            logger
                .ForContext(propertyName: "SourceContext", value: "BuildBot.Something")
                .Information("App information");
        }

        Assert.Equal(
            expected: ["Aspnet warning", "App information"],
            actual: events.ConvertAll(static e => e.MessageTemplate.Text),
            comparer: StringComparer.Ordinal
        );
    }

    [Theory]
    [InlineData("Default", "Trace", LogEventLevel.Verbose)]
    [InlineData("Default", "Debug", LogEventLevel.Debug)]
    [InlineData("Default", "Information", LogEventLevel.Information)]
    [InlineData("Default", "Warning", LogEventLevel.Warning)]
    [InlineData("Default", "Error", LogEventLevel.Error)]
    [InlineData("Default", "Critical", LogEventLevel.Fatal)]
    [InlineData("Default", "None", LogEventLevel.Fatal)]
    [InlineData("DEFAULT", " warning ", LogEventLevel.Warning)]
    [InlineData("Default", "Verbose", LogEventLevel.Information)]
    public static void DefaultLogLevelSetsTheMinimumLevel(string key, string value, LogEventLevel expectedMinimum)
    {
        IConfigurationRoot config = BuildLogLevelConfig(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Logging:LogLevel:" + key] = value }
        );

        using (Logger logger = new LoggerConfiguration().ApplyLogLevels(config).CreateLogger())
        {
            Assert.True(logger.IsEnabled(expectedMinimum), userMessage: "The expected minimum level should be enabled");

            if (expectedMinimum > LogEventLevel.Verbose)
            {
                Assert.False(
                    logger.IsEnabled(expectedMinimum - 1),
                    userMessage: "The level below the expected minimum should be disabled"
                );
            }
        }
    }

    [Fact]
    public static void CategoryLogLevelOverridesOnlyThatSource()
    {
        IConfigurationRoot config = BuildLogLevelConfig(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Logging:LogLevel:Default"] = "Debug",
                ["Logging:LogLevel:Noisy.Library"] = "Error",
            }
        );

        using (Logger logger = new LoggerConfiguration().ApplyLogLevels(config).CreateLogger())
        {
            ILogger noisy = logger.ForContext(propertyName: "SourceContext", value: "Noisy.Library.Component");
            ILogger app = logger.ForContext(propertyName: "SourceContext", value: "BuildBot.Something");

            Assert.False(noisy.IsEnabled(LogEventLevel.Warning), userMessage: "Overridden source should drop warnings");
            Assert.True(noisy.IsEnabled(LogEventLevel.Error), userMessage: "Overridden source should keep errors");
            Assert.True(app.IsEnabled(LogEventLevel.Debug), userMessage: "Other sources should use the default level");
        }
    }

    private static IConfigurationRoot BuildLogLevelConfig(IReadOnlyDictionary<string, string?> settings)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private sealed class CapturingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events;

        public CapturingSink(List<LogEvent> events)
        {
            this._events = events;
        }

        public void Emit(LogEvent logEvent)
        {
            this._events.Add(logEvent);
        }
    }
}
