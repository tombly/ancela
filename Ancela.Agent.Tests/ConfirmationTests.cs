using Ancela.Agent.SemanticKernel;
using Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Moq;

namespace Ancela.Agent.Tests;

/// <summary>
/// The tools the user confirms call by call (<see cref="ToolAttribute.Confirm"/>): the guard holds a
/// call until the reply before the message making it has held it, and so shown it to the user.
/// </summary>
public class ConfirmationTests
{
    private const string HeldDentist =
        "create_calendar_event(subject: Dentist; start: 2026-12-29T15:00:00; end: 2026-12-29T16:00:00)";

    private readonly Mock<ICalendarClient> _calendar = new();

    public ConfirmationTests()
    {
        _calendar
            .Setup(c => c.CreateEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeZoneInfo>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync((string subject, string start, string end, TimeZoneInfo _, string? _, string? _, bool _) =>
                new EventModel { Description = subject, Start = DateTimeOffset.Parse(start), End = DateTimeOffset.Parse(end) });
    }

    [Fact]
    public void OnlyAddingACalendarEvent_IsConfirmedCallByCall()
    {
        // The calendar is shared with others, and Ancela can't change or remove an event.
        KernelProfilePolicy.DeclaredFunctionNames.Where(KernelProfilePolicy.NeedsConfirmation)
            .Should().BeEquivalentTo(["create_calendar_event"]);
    }

    [Fact]
    public async Task ACall_IsHeld_AndSaysWhatToShowTheUser()
    {
        var kernel = GuardedChatKernel();

        var result = await AddEventAsync(kernel, Dentist());

        result.GetValue<object>()!.ToString().Should()
            .Contain(AutonomousToolGuardFilter.AwaitingConfirmationMarker)
            .And.Contain(HeldDentist, "the reply has to show the user the details that will be added");
        KernelData.Confirmations(kernel).Held.Should().Equal(HeldDentist);
        VerifyAdded(Times.Never());
    }

    [Fact]
    public async Task TheCallTheLastReplyHeld_IsMadeOnce()
    {
        var kernel = GuardedChatKernel(confirmed: [HeldDentist]);

        var first = await AddEventAsync(kernel, Dentist());
        var again = await AddEventAsync(kernel, Dentist());

        first.GetValue<EventModel>()!.Description.Should().Be("Dentist");
        again.GetValue<object>()!.ToString().Should().Contain(AutonomousToolGuardFilter.AwaitingConfirmationMarker,
            "one confirmation adds one event");
        VerifyAdded(Times.Once());
    }

    [Fact]
    public async Task AChangedCall_IsHeldAgain()
    {
        // "Make it 4": the user hasn't seen the new time, so it's put to them first.
        var kernel = GuardedChatKernel(confirmed: [HeldDentist]);

        await AddEventAsync(kernel, Dentist(start: "2026-12-29T16:00:00", end: "2026-12-29T17:00:00"));

        VerifyAdded(Times.Never());
        KernelData.Confirmations(kernel).Held.Should().Equal(
            "create_calendar_event(subject: Dentist; start: 2026-12-29T16:00:00; end: 2026-12-29T17:00:00)");
    }

    [Fact]
    public async Task TheConfirmingCall_MayWriteTheSameArgumentsDifferently()
    {
        // The model writes its arguments in any order, and sometimes writes out a default.
        var kernel = GuardedChatKernel(confirmed: [HeldDentist]);

        await AddEventAsync(kernel, new KernelArguments
        {
            ["end"] = "2026-12-29T16:00:00",
            ["isAllDay"] = "false",
            ["location"] = "",
            ["start"] = "2026-12-29T15:00:00",
            ["subject"] = "Dentist",
        });

        VerifyAdded(Times.Once());
    }

    [Fact]
    public async Task NoReplyHeldAnything_SoNothingIsConfirmed()
    {
        // A kernel Agent didn't set up: every call is held, never made.
        var kernel = GuardedChatKernel();
        kernel.Data.Remove("confirmations");

        await AddEventAsync(kernel, Dentist());

        VerifyAdded(Times.Never());
    }

    [Fact]
    public async Task AfterReadingEmail_AConfirmedEventIsStillAdded()
    {
        // Reading mail doesn't switch it off, as it does a send: an event has no attendees, so no
        // invitation goes out. The confirmation is what stands between a read and the calendar.
        var kernel = GuardedChatKernel(confirmed: [HeldDentist]);
        await kernel.InvokeAsync(KernelFunctionFactory.CreateFromMethod(() => "ok", functionName: "get_recent_emails"));

        await AddEventAsync(kernel, Dentist());

        VerifyAdded(Times.Once());
    }

    [Fact]
    public async Task AToolNotConfirmed_RunsAtOnce()
    {
        var kernel = GuardedChatKernel();

        var result = await kernel.InvokeAsync(KernelFunctionFactory.CreateFromMethod(() => "saved", functionName: "save_todo"));

        result.GetValue<string>().Should().Be("saved");
        KernelData.Confirmations(kernel).Held.Should().BeEmpty();
    }

    private static KernelArguments Dentist(string start = "2026-12-29T15:00:00", string end = "2026-12-29T16:00:00") =>
        new() { ["subject"] = "Dentist", ["start"] = start, ["end"] = end };

    private Task<FunctionResult> AddEventAsync(Kernel kernel, KernelArguments arguments) =>
        kernel.InvokeAsync(kernel.Plugins["ICloudPlugin"]["create_calendar_event"], arguments);

    private void VerifyAdded(Times times) =>
        _calendar.Verify(c => c.CreateEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeZoneInfo>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>()), times);

    private Kernel GuardedChatKernel(IReadOnlyList<string>? confirmed = null)
    {
        var plugins = new KernelPluginCollection();
        plugins.AddFromObject(new ICloudPlugin(_calendar.Object, Mock.Of<IMailClient>(), Mock.Of<IContactsClient>()), "ICloudPlugin");
        var kernel = new Kernel(plugins: plugins);
        kernel.Data["profile"] = KernelProfile.Chat;
        kernel.Data["isOwner"] = true;
        kernel.Data["confirmations"] = new ConfirmationLog(confirmed ?? []);
        kernel.FunctionInvocationFilters.Add(new ToolArgumentFilter());
        kernel.FunctionInvocationFilters.Add(new AutonomousToolGuardFilter(NullLogger<AutonomousToolGuardFilter>.Instance));
        return kernel;
    }
}
