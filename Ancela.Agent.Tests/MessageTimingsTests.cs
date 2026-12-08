using Ancela.Agent.Services;

namespace Ancela.Agent.Tests;

/// <summary>
/// One message's timings (the line ChatQueueProcessor logs): phases, model requests and tool calls
/// add up within the message's async flow, and "other" is the rest.
/// </summary>
public class MessageTimingsTests
{
    [Fact]
    public async Task PhasesModelRequestsAndTools_AddUp()
    {
        var timings = MessageTimings.Begin();

        using (MessageTimings.Measure("prepare"))
            await Task.Delay(20);
        using (MessageTimings.Measure("prepare"))
            await Task.Delay(20);
        timings.AddModelRequest(TimeSpan.FromMilliseconds(300));
        timings.AddModelRequest(TimeSpan.FromMilliseconds(200));
        timings.AddToolCall(TimeSpan.FromMilliseconds(50));

        Assert.InRange(timings.Ms("prepare"), 35, 1000);
        Assert.Equal(500, timings.ModelMs);
        Assert.Equal(2, timings.ModelRequests);
        Assert.Equal(50, timings.ToolMs);
        Assert.Equal(1, timings.ToolCalls);
        Assert.Equal(0, timings.Ms("save"));
    }

    [Fact]
    public async Task Other_IsTheTotalLessTheMeasuredParts()
    {
        var timings = MessageTimings.Begin();

        await Task.Delay(60);
        using (MessageTimings.Measure("save"))
            await Task.Delay(40);

        Assert.InRange(timings.OtherMs, 45, 1000);
        Assert.InRange(timings.OtherMs + timings.Ms("save"), 95, timings.TotalMs);
    }

    [Fact]
    public async Task TheStepsOfAMessage_AddToItsRecord_AndNotAnotherMessages()
    {
        var first = await Task.Run(async () =>
        {
            var record = MessageTimings.Begin();
            await Task.Run(() => MessageTimings.Current?.AddToolCall(TimeSpan.FromMilliseconds(10)));
            return record;
        });
        var second = await Task.Run(() => MessageTimings.Begin());

        Assert.Equal(1, first.ToolCalls);
        Assert.Equal(0, second.ToolCalls);
        Assert.True(second.MessageInProcess > first.MessageInProcess);
    }

    [Fact]
    public async Task OutsideAMessage_MeasuringDoesNothing()
    {
        await Task.Run(() =>
        {
            Assert.Null(MessageTimings.Current);
            using (MessageTimings.Measure("prepare")) { }
        });
    }
}
