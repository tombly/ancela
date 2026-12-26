using System.Collections.Concurrent;
using Microsoft.SemanticKernel;

namespace Ancela.Agent;

/// <summary>
/// For the tools the user confirms call by call (<see cref="SemanticKernel.ToolAttribute.Confirm"/>):
/// the calls one message may make because the reply before it held them and the user was shown
/// them, and the calls this message holds for the next. History keeps the held calls on the reply
/// (<see cref="Services.HistoryEntry.HeldCalls"/>), so the confirming message is allowed exactly
/// what the user saw. A call the reply held can be made once; any other call is held and shown.
/// </summary>
public sealed class ConfirmationLog(IEnumerable<string> confirmable)
{
    private readonly ConcurrentDictionary<string, byte> _confirmable =
        new(confirmable.Distinct().Select(call => new KeyValuePair<string, byte>(call, 0)), StringComparer.Ordinal);

    private readonly ConcurrentQueue<string> _held = new();

    public ConfirmationLog() : this([]) { }

    /// <summary>True, once, if the reply before this message held <paramref name="call"/>.</summary>
    public bool TryUse(string call) => _confirmable.TryRemove(call, out _);

    public void Hold(string call) => _held.Enqueue(call);

    /// <summary>The calls this message held, in order, once each.</summary>
    public IReadOnlyList<string> Held => [.. _held.Distinct()];

    /// <summary>
    /// A call as the user is shown it and as a confirmation matches it: each argument it gives, in the
    /// function's parameter order, leaving out any left empty or at its default. So the confirming
    /// message's call matches the one shown though the model wrote its arguments in another order, or
    /// wrote out isAllDay: false where the first call left it off.
    /// </summary>
    public static string Call(KernelFunction function, KernelArguments arguments)
    {
        var given = function.Metadata.Parameters
            .Select(p => (p.Name, Value: arguments.TryGetValue(p.Name, out var value) ? value?.ToString() : null, Default: p.DefaultValue?.ToString()))
            .Where(a => !string.IsNullOrEmpty(a.Value) && !string.Equals(a.Value, a.Default, StringComparison.OrdinalIgnoreCase))
            .Select(a => $"{a.Name}: {a.Value}");
        return $"{function.Name}({string.Join("; ", given)})";
    }
}
