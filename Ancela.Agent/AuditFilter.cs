using System.Diagnostics;
using System.Text.Json;
using Ancela.Agent.Services;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;

namespace Ancela.Agent;

/// <summary>
/// Automatically audits every Semantic Kernel plugin invocation.
/// Registered as IFunctionInvocationFilter so the kernel picks it up from DI.
/// </summary>
public class AuditFilter(IAuditLog _auditLog, CorrelationContext _correlation, ILogger<AuditFilter> _logger) : IFunctionInvocationFilter
{
    public async Task OnFunctionInvocationAsync(FunctionInvocationContext context, Func<FunctionInvocationContext, Task> next)
    {
        _logger.LogDebug("AuditFilter: {Plugin}.{Function}", context.Function.PluginName, context.Function.Name);

        var start = Stopwatch.GetTimestamp();
        string? error = null;

        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            var durationMs = (long)elapsed.TotalMilliseconds;
            MessageTimings.Current?.AddToolCall(elapsed);

            context.Kernel.Data.TryGetValue("userPhoneNumber", out var userPhone);
            context.Kernel.Data.TryGetValue("agentPhoneNumber", out var agentPhone);

            // Skip if no user context — filter may fire outside of a chat turn (e.g. tests).
            if (userPhone is not string userPhoneNumber)
            {
                _logger.LogWarning("AuditFilter: no user context for {Plugin}.{Function} — skipping", context.Function.PluginName, context.Function.Name);
            }
            else
                await _auditLog.LogAsync(new AuditEntry
                {
                    UserPhoneNumber = userPhoneNumber,
                    AgentPhoneNumber = agentPhone as string ?? string.Empty,
                    Timestamp = DateTimeOffset.UtcNow,
                    CorrelationId = _correlation.Current,
                    Actor = "agent",
                    Category = "tool",
                    Plugin = context.Function.PluginName ?? string.Empty,
                    Function = context.Function.Name,
                    Arguments = SerializeArguments(context.Arguments),
                    Result = error is null ? SerializeResult(context.Result) : null,
                    Success = error is null,
                    Error = error,
                    DurationMs = durationMs,
                });
        }
    }

    private static string? SerializeArguments(KernelArguments? args)
    {
        if (args is null || args.Count == 0)
            return null;
        try
        {
            return JsonSerializer.Serialize(args.ToDictionary(k => k.Key, k => k.Value?.ToString()));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Captures a tool result as JSON so the audit log preserves what the agent actually
    /// returned (not just a type name). Strings pass through untouched; complex objects are
    /// JSON-serialized; anything that fails to serialize falls back to ToString().
    /// </summary>
    /// <remarks>
    /// Takes the <see cref="FunctionResult"/> and unwraps it here rather than at the call site,
    /// because handing the wrapper to the serializer is what this method used to do and it never
    /// worked: <see cref="FunctionResult"/> holds <see cref="Kernel"/> and
    /// <see cref="KernelFunction"/> references, so serializing it throws, and the ToString()
    /// fallback then yields only the value's type name. That is why every tool returning an
    /// object recorded nothing useful — web_search as <c>SearchResult[]</c>, YNAB as
    /// <c>CategoryModel[]</c> — which is exactly the evidence needed when the agent reports
    /// something wrong.
    /// </remarks>
    private static string? SerializeResult(FunctionResult? result)
    {
        object? value;
        try
        {
            value = result?.GetValue<object>();
        }
        catch
        {
            // Auditing must never throw: this runs inside a finally block, where an exception
            // would replace the tool's own.
            return Truncate(result?.ToString());
        }

        switch (value)
        {
            case null:
                return null;
            // Already a string (e.g. rule decisions, SMS text) — store as-is, just truncate.
            case string s:
                return Truncate(s);
        }

        try
        {
            return TruncateJson(JsonSerializer.Serialize(value));
        }
        catch
        {
            return Truncate(value.ToString());
        }
    }

    private const int MaxResultLength = 2000;

    private static string? Truncate(string? value, int maxLength = MaxResultLength)
    {
        if (value is null) return null;
        return value.Length > maxLength ? value[..maxLength] + "…" : value;
    }

    /// <summary>
    /// JSON-aware truncation: short payloads are returned verbatim; over-long ones are wrapped
    /// in a valid JSON envelope carrying a preview, so downstream readers always get parseable
    /// JSON rather than a string cut mid-token.
    /// </summary>
    private static string TruncateJson(string json, int maxLength = MaxResultLength)
    {
        if (json.Length <= maxLength)
            return json;

        return JsonSerializer.Serialize(new
        {
            truncated = true,
            originalLength = json.Length,
            preview = json[..maxLength],
        });
    }
}
