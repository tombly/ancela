using Ancela.FunctionApp;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace Ancela.Agent.Tests;

/// <summary>
/// Pins that the app's logs don't carry what users wrote or tools read, and are written once. They
/// are kept in Log Analytics, and until 2026-11 the app logged at Trace, where Semantic Kernel writes every
/// tool call's arguments and result.
/// </summary>
public class LoggingTests
{
    [Fact]
    public void ToolArgumentsAndResults_AreNotLogged()
    {
        using var factory = AppLoggers();

        factory.CreateLogger("Microsoft.SemanticKernel.KernelFunction").IsEnabled(LogLevel.Trace)
            .Should().BeFalse("Semantic Kernel logs a tool call's arguments and result at Trace");
    }

    [Fact]
    public void RequestUrls_AreNotLogged()
    {
        using var factory = AppLoggers();

        factory.CreateLogger("System.Net.Http.HttpClient.images.LogicalHandler").IsEnabled(LogLevel.Information)
            .Should().BeFalse("a URL can come from an email, such as a linked image's");
        factory.CreateLogger("System.Net.Http.HttpClient.images.LogicalHandler").IsEnabled(LogLevel.Warning)
            .Should().BeTrue();
    }

    [Fact]
    public void EachHttpRequest_IsNotLoggedByAspNetCore()
    {
        // Eight lines a request, billed per gigabyte in Log Analytics: a flood of forged webhook
        // calls would cost mostly in these.
        using var factory = AppLoggers();

        factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Information).Should().BeFalse();
        factory.CreateLogger("Microsoft.AspNetCore.Routing.EndpointMiddleware").IsEnabled(LogLevel.Information).Should().BeFalse();
        factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    [Fact]
    public void EachSignIn_IsNotLogged_ButAFailedOneIs()
    {
        // About 25 lines for every token the managed identity fetched. The Azure SDKs log under
        // their package names (Microsoft.Extensions.Azure's forwarder; MSAL's lines come through
        // Azure.Identity's).
        using var factory = AppLoggers();

        factory.CreateLogger("Azure.Identity").IsEnabled(LogLevel.Information).Should().BeFalse();
        factory.CreateLogger("Azure.Core").IsEnabled(LogLevel.Information).Should().BeFalse();
        factory.CreateLogger("Azure.Identity").IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    [Fact]
    public void NothingIsWrittenToTheConsole()
    {
        // The Functions host keeps each line a function logs; a console copy doubled the logs,
        // and the host builder adds a console logger whatever the app does.
        using var factory = LoggerFactory.Create(logging => logging.AddConsole().AddAncelaLogging());

        factory.CreateLogger<ChatQueueProcessor>().IsEnabled(LogLevel.Critical)
            .Should().BeFalse("the console is the only logger here, and it is off");
    }

    [Fact]
    public void AppLogs_StillReachInformation()
    {
        using var factory = AppLoggers();

        factory.CreateLogger<ChatQueueProcessor>().IsEnabled(LogLevel.Information).Should().BeTrue();
    }

    // The app's logging as in Azure, where the Functions host's logger keeps what the app logs.
    private static ILoggerFactory AppLoggers() =>
        LoggerFactory.Create(logging => logging.AddProvider(new FunctionsHostStandIn()).AddAncelaLogging());

    private sealed class FunctionsHostStandIn : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) { }
        public void Dispose() { }
    }
}
