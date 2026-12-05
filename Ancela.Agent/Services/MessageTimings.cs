using System.ClientModel.Primitives;
using System.Diagnostics;

namespace Ancela.Agent.Services;

/// <summary>
/// Where one message's time went, for the one line <c>ChatQueueProcessor</c> logs when it has
/// answered: preparing the request (history, projects), the model's requests, the tools, saving
/// history and sending the reply. Like <see cref="CorrelationContext"/> it follows the message's
/// async flow, so the steps add to it without being handed it. Times and counts only: logs are
/// kept in Log Analytics and must never carry a message's text or tool data.
/// </summary>
public static class MessageTimings
{
    private static readonly AsyncLocal<Record?> _current = new();
    private static int _messagesInProcess;

    /// <summary>Starts timing the message this async flow handles from here on.</summary>
    public static Record Begin()
    {
        var record = new Record(Interlocked.Increment(ref _messagesInProcess));
        _current.Value = record;
        return record;
    }

    /// <summary>The message being timed in this async flow, if any (none in tests and autonomous runs).</summary>
    public static Record? Current => _current.Value;

    /// <summary>Adds the time until the returned value is disposed to <paramref name="phase"/>.</summary>
    public static IDisposable Measure(string phase) => new Measurement(_current.Value, phase);

    public sealed class Record(int messageInProcess)
    {
        private readonly Lock _lock = new();
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly Dictionary<string, TimeSpan> _phases = [];
        private TimeSpan _model;
        private TimeSpan _tools;

        public int MessageInProcess { get; } = messageInProcess;
        public int ModelRequests { get; private set; }
        public int ToolCalls { get; private set; }

        public void Add(string phase, TimeSpan elapsed)
        {
            lock (_lock)
                _phases[phase] = _phases.GetValueOrDefault(phase) + elapsed;
        }

        public void AddModelRequest(TimeSpan elapsed)
        {
            lock (_lock)
            {
                _model += elapsed;
                ModelRequests++;
            }
        }

        public void AddToolCall(TimeSpan elapsed)
        {
            lock (_lock)
            {
                _tools += elapsed;
                ToolCalls++;
            }
        }

        public long Ms(string phase)
        {
            lock (_lock)
                return (long)_phases.GetValueOrDefault(phase).TotalMilliseconds;
        }

        public long ModelMs
        {
            get { lock (_lock) return (long)_model.TotalMilliseconds; }
        }

        public long ToolMs
        {
            get { lock (_lock) return (long)_tools.TotalMilliseconds; }
        }

        public long TotalMs => (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;

        /// <summary>
        /// The total less every measured part: looking up the sender, the framework between model
        /// requests and tools. Model requests and tools don't overlap, since the model waits for
        /// its tools, and the phases are measured outside both, except "media": describing a
        /// picture is a model request, so with pictures this comes out low.
        /// </summary>
        public long OtherMs
        {
            get
            {
                lock (_lock)
                {
                    var measured = _phases.Values.Aggregate(TimeSpan.Zero, (sum, t) => sum + t) + _model + _tools;
                    return Math.Max(0, TotalMs - (long)measured.TotalMilliseconds);
                }
            }
        }
    }

    private sealed class Measurement(Record? record, string phase) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();

        public void Dispose() => record?.Add(phase, Stopwatch.GetElapsedTime(_start));
    }
}

/// <summary>
/// Times each request to the model, retries included, into <see cref="MessageTimings"/>: the
/// model is where most of a reply's time goes, and it makes several requests when it calls tools.
/// Added to the OpenAI client's pipeline in the Functions app.
/// </summary>
public sealed class ModelRequestTiming : PipelinePolicy
{
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            ProcessNext(message, pipeline, currentIndex);
        }
        finally
        {
            MessageTimings.Current?.AddModelRequest(Stopwatch.GetElapsedTime(start));
        }
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            await ProcessNextAsync(message, pipeline, currentIndex);
        }
        finally
        {
            MessageTimings.Current?.AddModelRequest(Stopwatch.GetElapsedTime(start));
        }
    }
}
