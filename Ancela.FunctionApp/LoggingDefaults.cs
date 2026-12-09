using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Ancela.FunctionApp;

/// <summary>
/// What the app logs. Its logs are kept in Log Analytics, so a log line must not carry what a user
/// wrote or what a tool read; the audit log is the record of those.
/// </summary>
public static class LoggingDefaults
{
    public static ILoggingBuilder AddAncelaLogging(this ILoggingBuilder logging) => logging
        // No console copy. Every line logged in a function also reaches Log Analytics through the
        // Functions host (Function.<name>.User), so the console's copy (Host.Function.Console, in
        // two rows a line) doubled the logs: 2.4 of the 5.3 MB in the three days to 2026-12-07.
        // Only the worker's start and stop lines were the console's alone. The host builder adds
        // a console logger itself, so it is switched off rather than not added. A crash still
        // shows: .NET writes an unhandled exception to stderr.
        .AddFilter<ConsoleLoggerProvider>(null, LogLevel.None)
        // Information, not Trace: at Trace, Semantic Kernel logs every tool call's arguments and
        // result, and 618 argument and 608 result lines reached Log Analytics in the 30 days to
        // 2026-11-02.
        .SetMinimumLevel(LogLevel.Information)
        // HttpClient logs each request's URL at Information, and some URLs are built from what a
        // tool read: a linked image in an email, a place name to look up.
        .AddFilter("System.Net.Http.HttpClient", LogLevel.Warning)
        // ASP.NET Core logs every HTTP request in eight lines (request starting, routing, endpoint
        // executing and executed, request finished), half of what a webhook call wrote to Log
        // Analytics; the Functions host logs each invocation anyway. A flood of forged webhook
        // calls is billed by the gigabyte of logs it makes (2026-12-06).
        .AddFilter("Microsoft.AspNetCore", LogLevel.Warning)
        // The Azure SDKs log each sign-in step at Information: every token the managed identity
        // fetches (for Cosmos, Service Bus, the Key Vault) wrote about 25 lines, MSAL's under
        // Azure.Identity and the token request's under Azure.Core. They were 208 of the 715 KB
        // logged in the 30 hours to 2026-12-09, three lines in four of the app's own. A failed
        // sign-in still shows: those are warnings and errors.
        .AddFilter("Azure", LogLevel.Warning);
}
