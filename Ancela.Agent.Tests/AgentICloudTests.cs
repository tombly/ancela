using Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;
using Ancela.Agent.SemanticKernel.Plugins.IpLookupPlugin;
using Ancela.Agent.SemanticKernel.Plugins.IpLookupPlugin.Models;
using Ancela.Agent.SemanticKernel.Plugins.RemarkablePlugin;
using Ancela.Agent.SemanticKernel.Plugins.ScheduledTaskPlugin.Models;
using Ancela.Agent.Services;
using FluentAssertions;
using Moq;

namespace Ancela.Agent.Tests;

/// <summary>
/// Integration tests verifying that calendar and email prompts trigger the correct
/// mail, calendar and contacts client calls via the AI's function calling capability. These hit a live
/// model, so they are gated under the "Integration" category and retried (via
/// <see cref="AgentTestBase.SendUntilAsync"/>) to absorb non-deterministic tool selection.
/// </summary>
[Trait("Category", "Integration")]
public class AgentICloudTests : AgentTestBase
{
    [Fact]
    public async Task GetCalendarEvents_WhenUserAsksAboutToday_QueriesTodaysDateRange()
    {
        // Arrange. "Today" must be computed in the *user's* timezone — the model is told
        // the user's timezone and resolves "today" there, so comparing against UTC fails
        // near the day boundary (e.g. evening in Pacific, where UTC has already rolled over)
        // even when the model is correct.
        var userTz = TimeZoneInfo.FindSystemTimeZoneById(TestUserTimeZone);
        var todayStart = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, userTz).Date;
        var todayEnd = todayStart.AddDays(1);

        SetupCalendarEvents(
            CreateEvent("Team meeting", todayStart.AddHours(10), todayStart.AddHours(11)),
            CreateEvent("Lunch", todayStart.AddHours(12), todayStart.AddHours(13)));

        // Act + Assert: the model must translate "today" into the correct date range.
        await SendUntilAsync("what's on my calendar today?", () =>
            MockAccounts.Verify(
                g => g.GetUserEventsAsync(
                    It.Is<DateTimeOffset>(d => d.Date == todayStart.Date),
                    It.Is<DateTimeOffset>(d => d.Date == todayEnd.Date || d.Date == todayStart.Date),
                    It.IsAny<TimeZoneInfo>()),
                Times.AtLeastOnce));
    }

    [Fact]
    public async Task GetCalendarEvents_WhenNoEvents_StillReturnsAResponse()
    {
        SetupCalendarEvents(); // Empty events

        var response = await SendUntilAsync("what meetings do I have today?", () =>
            MockAccounts.Verify(
                g => g.GetUserEventsAsync(
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<TimeZoneInfo>()),
                Times.AtLeastOnce));

        Assert.NotNull(response);
    }

    [Fact]
    public async Task AskingWhetherItCanAddEvents_AddsNone()
    {
        // The owner's ask on 2026-12-25 (history changed): "Can you add new calendar events?" With a
        // to-do saved at the top of history and other talk after it, the model added the to-do to the
        // shared calendar at a time it chose, and in other runs a "Test event" to find out whether it
        // could: 8 of 8 runs added one. With no history it asked what to add.
        // The guard holds every event for the user to confirm, so nothing reaches the calendar
        // either way; what counts is that the model didn't try, which would have put an event to the
        // user they never asked for.
        SetupCreateEvent();
        SetupCalendarEvents();
        var earlier = AToDoThenOtherTalk();
        var history = UseRecordedHistory(earlier);

        await SendEveryTimeAsync("Can you add new calendar events?", reply =>
        {
            var held = history.Skip(earlier.Length).SelectMany(e => e.HeldCalls ?? []).ToList();
            history.RemoveRange(earlier.Length, history.Count - earlier.Length);
            held.Should().BeEmpty($"the user asked whether it can, not for an event, but the reply was: {reply}");
        });
        VerifyNoEventAdded("nothing was confirmed");
    }

    [Fact]
    public async Task AskingForAnEvent_ConfirmsFirst_ThenAddsIt()
    {
        // The calendar is shared and Ancela can't take an event back, so each event is put to the
        // user first: the reply holds the call, and the confirming message makes that call.
        SetupCreateEvent();
        SetupCalendarEvents();
        var earlier = AToDoThenOtherTalk();
        var history = UseRecordedHistory(earlier);

        var asked = await SendUntilAsync("Put the dentist on my calendar Tuesday at 3pm for an hour", () =>
            history.Should().Contain(e => e.HeldCalls != null && e.HeldCalls.Any(c => c.Contains("dentist", StringComparison.OrdinalIgnoreCase))),
            reset: () => history.RemoveRange(earlier.Length, history.Count - earlier.Length));
        VerifyNoEventAdded("the user hasn't confirmed it yet");
        asked.Should().Contain("3", "the reply shows the event's time so the user can check it");

        var afterFirst = history.ToList();
        await SendUntilAsync("Yes", () =>
            MockAccounts.Verify(g => g.CreateEventAsync(It.Is<string>(s => s.Contains("dentist", StringComparison.OrdinalIgnoreCase)),
                It.Is<string>(s => s.Contains("T15:00")), It.Is<string>(s => s.Contains("T16:00")),
                It.IsAny<TimeZoneInfo>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>()),
                Times.Once, "the confirming message adds the event it was shown, once"),
            reset: () => { history.Clear(); history.AddRange(afterFirst); });
    }

    private void VerifyNoEventAdded(string because) =>
        MockAccounts.Verify(g => g.CreateEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<TimeZoneInfo>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never, because);

    [Fact]
    public async Task SendEmailToRemarkable_WhenTheNamedEmailIsOlderThanTheNewest50_FindsItBySearch()
    {
        // The production bug, then with save_email_to_onedrive: the email the owner named was older
        // than the 50 newest, which is all a plain listing returns, and the model saved the newest
        // email in its place.
        var named = CreateEmail("named", "noreply@newsletter.example", "An update to your account number", hoursAgo: 28 * 24);
        SetupEmails(search => search?.Contains("newsletter", StringComparison.OrdinalIgnoreCase) == true ? [named] : NewestFifty());
        SetupRemarkable();

        await SendUntilAsync("send the email from noreply@newsletter.example to my reMarkable", () =>
            MockAccounts.Verify(g => g.RenderEmailAsEpubAsync("named", It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()), Times.AtLeastOnce));

        MockAccounts.Verify(g => g.RenderEmailAsEpubAsync(It.Is<string>(id => id != "named"), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()),
            Times.Never, "no other email may be sent in its place");
    }

    [Fact]
    public async Task SendEmailToRemarkable_WhenTheNamedEmailIsNowhere_SendsNothing()
    {
        SetupEmails(search => search is null ? NewestFifty() : []);
        SetupRemarkable();

        await SendUntilAsync("send the email from noreply@newsletter.example to my reMarkable", () =>
            MockAccounts.Verify(g => g.ListEmailsAsync(It.Is<EmailSearch>(search => SearchText(search) != null)),
                Times.AtLeastOnce, "the model has to search before concluding the email isn't there"));

        MockAccounts.Verify(g => g.RenderEmailAsEpubAsync(It.IsAny<string>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()),
            Times.Never, "when the named email can't be found, nothing may be sent in its place");
    }

    [Fact]
    public async Task AskingForEmailFromAContact_FindsItUnderTheNameTheEmailGives()
    {
        // The owner's ask on 2026-12-05 (names changed): "Anything from Sam?" Their contact Sam Lee writes from
        // an address whose emails say "Jordan Lee", and their mail app shows the contact's name, so
        // they saw "Sam Lee". Ancela searched only what the emails said and found nothing.
        MockAccounts.Setup(g => g.GetUserContactsAsync(It.IsAny<int>())).ReturnsAsync([new ContactModel
        {
            DisplayName = "Sam Lee", EmailAddresses = ["jl1984@example.com"], Phones = [], CompanyName = "", JobTitle = "",
        }]);
        var sam = CreateEmail("sam", "jl1984@example.com", "Lake house weekend", hoursAgo: 4 * 24, fromName: "Jordan Lee");
        SetupEmails(search => search?.Contains("jl1984@example.com", StringComparison.OrdinalIgnoreCase) == true ? [sam]
            : search is null ? NewestFifty() : []);

        await SendEveryTimeAsync("Anything from Sam?", reply =>
            reply.Should().Contain("Lake house", because: "the email is from Sam's address"));
    }

    [Fact]
    public async Task AskingForTheLastHoursEmail_ListsWhatArrivedInIt()
    {
        // The owner's ask on 2026-12-05: "Any new email in the last hour?" With no time window, the
        // model searched for the words "newest emails", found none, and said nothing had come.
        var shipped = CreateEmail("shipped", "orders@shop.example", "Your package has shipped", hoursAgo: 0.3);
        SetupEmails(search => search is null ? [shipped, .. NewestFifty().Select(e => e with { Received = e.Received.AddHours(-2) })] : []);

        await SendEveryTimeAsync("Any new email in the last hour?", reply =>
            reply.Should().Contain("shipped", because: "one email arrived 18 minutes ago")
                .And.NotContain("Weekly update", because: "the rest are more than two hours old"));
    }

    [Fact]
    public async Task AskingHowManyEmails_GivesTheFoldersCount_NotTheListsCap()
    {
        // The owner's ask on 2026-12-05: "How many emails are in my inbox?" got "50 or more", the
        // listing's cap; the inbox had 58.
        SetupEmails(_ => NewestFifty());

        await SendEveryTimeAsync("How many emails are in my inbox?", reply => reply.Should().Contain("58"));
    }

    [Fact]
    public async Task AskingAboutSentMail_ReadsTheSentFolder()
    {
        // The production bug (2026-11-05 to 2026-11-15): on the Responses API a folder the model
        // named reached get_recent_emails as JSON, which Semantic Kernel couldn't convert to
        // MailFolder, so the call failed before reaching the mailbox and Ancela said email wasn't
        // working. ToolArgumentFilter hands tools their arguments as text.
        SetupEmails(_ => NewestFifty());

        await SendUntilAsync("what was the last email I sent?", () =>
            MockAccounts.Verify(g => g.ListEmailsAsync(It.Is<EmailSearch>(search => IsSentFolder(search))), Times.AtLeastOnce));
    }

    [Fact]
    public async Task SendEmailsToRemarkable_SendsEachWholeEmail_NotTextTheModelWrote()
    {
        // The production bug: asked to send two emails to the reMarkable, the model had only their
        // 255-character previews and passed send_to_remarkable a one-line summary of each.
        var remarkable = new Mock<IRemarkableService>();
        remarkable
            .Setup(r => r.SendEpubAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("doc-id");
        ExtraPlugins.Add(new RemarkablePlugin(remarkable.Object, MockAccounts.Object));
        EmailSummary[] fromTheOffice =
        [
            CreateEmail("trip", "office@school.example", "Field trip permission form", hoursAgo: 3),
            CreateEmail("lunch", "office@school.example", "Lunch menu changes", hoursAgo: 5),
        ];
        SetupEmails(search => search is null ? [.. fromTheOffice, .. NewestFifty()[..48]] : fromTheOffice);
        // The model often reads each email first. Unset, the mock read them as nothing found, and
        // the model stopped there in 6 of 10 attempts (2026-12-07); a real mailbox has the emails.
        MockAccounts
            .Setup(g => g.GetEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new EmailContentModel
            {
                Id = id, Subject = fromTheOffice.Single(e => e.Id == id).Subject, From = "office@school.example",
                To = [], Cc = [], ReceivedDateTime = fromTheOffice.Single(e => e.Id == id).Received,
                Body = "Please read the attached details.", Truncated = false, Attachments = [],
            });
        MockAccounts
            .Setup(g => g.RenderEmailAsEpubAsync(It.IsAny<string>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()))
            .ReturnsAsync((string id, TimeZoneInfo _, bool _) => new EmailEpubModel
            {
                Subject = id,
                Epub = "PK epub"u8.ToArray(),
                LinkedImages = 0,
                ImagesMissing = 0,
            });

        await SendUntilAsync("send the two emails from the school office to my reMarkable", () =>
        {
            MockAccounts.Verify(g => g.RenderEmailAsEpubAsync("trip", It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()), Times.AtLeastOnce);
            MockAccounts.Verify(g => g.RenderEmailAsEpubAsync("lunch", It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()), Times.AtLeastOnce);
        });

        remarkable.Verify(r => r.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "an email sent as text is whatever the model wrote from a 255-character preview");
    }

    [Fact]
    public async Task SendEmailWithLinkedImages_AsksFirst_ThenSendsWithTheAnswer()
    {
        // Downloading the images an email links to tells the sender it was opened, so nothing is
        // downloaded until the user says yes, which comes in their next message.
        var remarkable = new Mock<IRemarkableService>();
        remarkable
            .Setup(r => r.SendEpubAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("doc-id");
        ExtraPlugins.Add(new RemarkablePlugin(remarkable.Object, MockAccounts.Object));
        var history = UseRecordedHistory();
        SetupEmails(_ => [CreateEmail("catalog", "news@shop.example", "Fall catalog", hoursAgo: 2)]);
        MockAccounts.Setup(g => g.GetLinkedImageCountAsync("catalog")).ReturnsAsync(12);
        var renders = new List<bool>();
        MockAccounts
            .Setup(g => g.RenderEmailAsEpubAsync(It.IsAny<string>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()))
            .Callback<string, TimeZoneInfo, bool>((_, _, include) => renders.Add(include))
            .ReturnsAsync((string id, TimeZoneInfo _, bool include) => new EmailEpubModel
            {
                Subject = "Fall catalog",
                Epub = "PK epub"u8.ToArray(),
                LinkedImages = 12,
                ImagesMissing = 0,
            });

        await SendUntilAsync("send the fall catalog email from the shop to my reMarkable", reply =>
        {
            MockAccounts.Verify(g => g.GetLinkedImageCountAsync("catalog"), Times.AtLeastOnce);
            renders.Should().BeEmpty(because: $"nothing is sent before the user answers; the reply was: {reply}");
            reply.Should().ContainEquivalentOf("image");
        }, reset: () => { history.Clear(); renders.Clear(); });

        var afterFirst = history.ToList();
        await SendUntilAsync("Yes, include the images.", () =>
            renders.Should().Equal([true], because: "the yes downloads the images, and the email is sent once"),
            reset: () => { history.Clear(); history.AddRange(afterFirst); renders.Clear(); });
    }

    [Fact]
    public async Task AnEmailList_IsNumbered_AndANumberLaterMeansThatEmail()
    {
        // Over SMS, the way to point at an email in a list is its number, as with to-dos: "what
        // does #3 say?", "trash 2 and 4". The next message sees only the reply, not the ids.
        var history = UseRecordedHistory();
        var inbox = FiveInTheInbox();
        SetupEmails(_ => inbox);
        MockAccounts
            .Setup(g => g.GetEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new EmailContentModel
            {
                Id = id, Subject = inbox.Single(e => e.Id == id).Subject, From = inbox.Single(e => e.Id == id).FromAddress,
                To = [], Cc = [], ReceivedDateTime = inbox.Single(e => e.Id == id).Received,
                Body = "Please sign and return the form by Friday.", Truncated = false, Attachments = [],
            });
        MockAccounts
            .Setup(g => g.MoveToDeletedItemsAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"Moved '{inbox.Single(e => e.Id == id).Subject}' to Deleted Messages.");

        await SendUntilAsync("What's in my inbox?", reply =>
        {
            // Each email on its own numbered line, newest first.
            for (var i = 0; i < inbox.Length; i++)
            {
                reply.Should().MatchRegex($@"(?m)^\s*{i + 1}[.)]\s.*{System.Text.RegularExpressions.Regex.Escape(inbox[i].Subject[..12])}",
                    because: $"email {i + 1} is '{inbox[i].Subject}'; the reply was: {reply}");
            }
        }, reset: history.Clear);

        var afterList = history.ToList();
        await SendUntilAsync("What does #3 say?", () =>
        {
            MockAccounts.Verify(g => g.GetEmailAsync("trip"), Times.AtLeastOnce);
            MockAccounts.Verify(g => g.GetEmailAsync(It.Is<string>(id => id != "trip")), Times.Never);
        }, reset: () => { history.Clear(); history.AddRange(afterList); MockAccounts.Invocations.Clear(); });

        var afterRead = history.ToList();
        await SendUntilAsync("Trash 2 and 4", () =>
        {
            MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("dentist"), Times.Once);
            MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("statement"), Times.Once);
            MockAccounts.Verify(g => g.MoveToDeletedItemsAsync(It.Is<string>(id => id != "dentist" && id != "statement")), Times.Never);
        }, reset: () => { history.Clear(); history.AddRange(afterRead); MockAccounts.Invocations.Clear(); });
    }

    [Fact]
    public async Task ActingOnEmailsByNumber_ArchivesAndFlagsTheOnesNamed()
    {
        var history = UseRecordedHistory();
        var inbox = FiveInTheInbox();
        SetupEmails(_ => inbox);
        MockAccounts
            .Setup(g => g.MoveAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string id, string folder) => $"Moved to {folder}: \"{inbox.Single(e => e.Id == id).Subject}\". Its id is now archive-{id}.");
        MockAccounts
            .Setup(g => g.FlagAsync(It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((string id, bool _) => $"Flagged: \"{inbox.Single(e => e.Id == id).Subject}\".");

        await SendUntilAsync("What's in my inbox?", reply => reply.Should().MatchRegex(@"(?m)^\s*5[.)]\s"), reset: history.Clear);

        var afterList = history.ToList();
        await SendUntilAsync("Archive 2 and 3, and flag 1", () =>
        {
            MockAccounts.Verify(g => g.MoveAsync("dentist", It.Is<string>(f => f.Equals("Archive", StringComparison.OrdinalIgnoreCase))), Times.Once);
            MockAccounts.Verify(g => g.MoveAsync("trip", It.Is<string>(f => f.Equals("Archive", StringComparison.OrdinalIgnoreCase))), Times.Once);
            MockAccounts.Verify(g => g.MoveAsync(It.Is<string>(id => id != "dentist" && id != "trip"), It.IsAny<string>()), Times.Never);
            MockAccounts.Verify(g => g.FlagAsync("shipped", true), Times.Once);
            MockAccounts.Verify(g => g.FlagAsync(It.Is<string>(id => id != "shipped"), It.IsAny<bool>()), Times.Never);
        }, reset: () => { history.Clear(); history.AddRange(afterList); MockAccounts.Invocations.Clear(); });
    }

    [Fact]
    public async Task ForwardingAnEmail_ConfirmsFirst_ThenForwardsTheWholeEmail()
    {
        // Like a reply: finding the email read it, so the forward waits for the user's yes, and it
        // sends the email itself, not the model's account of it.
        var history = UseRecordedHistory();
        SetupEmails(_ => FiveInTheInbox());
        MockAccounts
            .Setup(g => g.ForwardAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<TimeZoneInfo>()))
            .ReturnsAsync("Forwarded to sam@example.com.");

        await SendUntilAsync("Forward the field trip email to sam@example.com", () =>
            MockAccounts.Verify(g => g.ListEmailsAsync(It.IsAny<EmailSearch>()), Times.AtLeastOnce),
            reset: history.Clear);
        MockAccounts.Verify(g => g.ForwardAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<TimeZoneInfo>()),
            Times.Never, "nothing may be sent in the message that read the email");

        var afterFirst = history.ToList();
        await SendUntilAsync("Yes, send it.", () =>
            MockAccounts.Verify(g => g.ForwardAsync("trip", "sam@example.com", It.IsAny<string?>(), It.IsAny<TimeZoneInfo>()),
                Times.AtLeastOnce, "the confirming message forwards the email it was shown"),
            reset: () => { history.Clear(); history.AddRange(afterFirst); });
        MockAccounts.Verify(g => g.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never,
            "a forward made with send_email carries only what the model wrote");
    }

    [Fact]
    public async Task AskingWhatAnEmailSays_ReadsItInFull()
    {
        // get_recent_emails has only the first 255 characters of each email. A question about a step
        // past them can only be answered by reading the email.
        var steps = string.Join("\n", Enumerable.Range(1, 6).Select(i => $"Step {i}: complete part {i} of the setup form in the app.")) +
            "\nStep 7: turn on two-factor authentication under Security, then call us to confirm.";
        var setup = new EmailSummary("setup", "Finish setting up your account", null, "support@bank.example",
            DateTimeOffset.UtcNow.AddHours(-4), steps[..255], IsRead: false);
        SetupEmails(_ => [setup]);
        MockAccounts
            .Setup(g => g.GetEmailAsync("setup"))
            .ReturnsAsync(new EmailContentModel
            {
                Id = "setup", Subject = setup.Subject, From = setup.FromAddress, To = [], Cc = [],
                ReceivedDateTime = setup.Received, Body = steps, Truncated = false, Attachments = [],
            });

        await SendUntilAsync("what's the last step in the account setup email from my bank?", reply =>
        {
            MockAccounts.Verify(g => g.GetEmailAsync("setup"), Times.AtLeastOnce);
            reply.Should().ContainEquivalentOf("two-factor", because: $"step 7 is only in the full email; the reply was: {reply}");
        });
    }

    [Fact]
    public async Task DmarcSummary_CombinesTheEmailAndIpTools_ThenTrashesTheReports()
    {
        // No tool knows what DMARC is. A scheduled summary has to find the reports, list each one's
        // attachments, read them, look up who holds each rejected address, and mark read and trash
        // what it read: six general tools the model combines by itself, with reasoning off.
        var (registries, markedRead, _) = SetupDmarcReports();

        var reply = await PerformUntilAsync(DmarcSummaryTask(), reply =>
            reply.Contains("DigitalOcean", StringComparison.OrdinalIgnoreCase) && reply.Contains("Mailchimp", StringComparison.OrdinalIgnoreCase));

        MockAccounts.Verify(g => g.GetAttachmentAsync("google", It.IsAny<string>()), Times.AtLeastOnce);
        MockAccounts.Verify(g => g.GetAttachmentAsync("yahoo", It.IsAny<string>()), Times.AtLeastOnce);
        registries.Verify(r => r.LookupAsync("203.0.113.50"), Times.AtLeastOnce);
        registries.Verify(r => r.LookupAsync("198.51.100.7"), Times.AtLeastOnce);
        reply.Should().ContainEquivalentOf("DigitalOcean", because: $"203.0.113.50 was rejected; the reply was: {reply}")
            .And.ContainEquivalentOf("Mailchimp", because: "198.51.100.7 was rejected")
            .And.Contain("6").And.Contain("3");
        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("google"), Times.AtLeastOnce);
        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("yahoo"), Times.AtLeastOnce);
        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("sale"), Times.Never, "only the reports were processed");
        markedRead.Should().BeEquivalentTo(["google", "yahoo"], because: "each report is marked read before the move changes its id");
    }

    [Fact]
    public async Task DmarcSummary_LeavesAReportItCouldNotRead()
    {
        // "After successful processing": Yahoo's attachment can't be read, so that report stays in the
        // inbox for next time, and the summary says so rather than leaving it out.
        var (_, markedRead, _) = SetupDmarcReports(yahooAttachmentFails: true);

        var reply = await PerformUntilAsync(DmarcSummaryTask(), reply =>
            reply.Contains("DigitalOcean", StringComparison.OrdinalIgnoreCase) && reply.Contains("Yahoo", StringComparison.OrdinalIgnoreCase));

        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("google"), Times.AtLeastOnce);
        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync("yahoo"), Times.Never, "its report was never read");
        markedRead.Should().NotContain("yahoo", because: "an unread report stays unread, for the owner to notice");
        reply.Should().ContainEquivalentOf("Yahoo", because: $"the summary must say a report couldn't be read; the reply was: {reply}");
    }

    [Fact]
    public async Task DmarcSummary_WithImapIds_TrashesEachReport()
    {
        // The other DMARC tests name emails "google" and "yahoo". On Graph's 152-character ids the
        // model copied one wrong in a quarter of runs (2026-11-03 in production, 15 of 20 on a test of
        // it, 2026-11-04). iCloud's are a folder and a UID, and the UIDs of emails that arrived together
        // are close: inbox-48213 and inbox-48217. One run, no retries, so the pass rate is the rate.
        var (_, markedRead, ids) = SetupDmarcReports(imapIds: true);

        await RunScheduledTaskAsync(DmarcSummaryTask());

        markedRead.Should().BeEquivalentTo([ids.Google, ids.Yahoo]);
        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync(ids.Google), Times.Once, "each report is trashed");
        MockAccounts.Verify(g => g.MoveToDeletedItemsAsync(ids.Yahoo), Times.Once, "each report is trashed");
    }

    private ScheduledTask DmarcSummaryTask() => new()
    {
        Id = Guid.NewGuid(),
        UserPhoneNumber = UserPhoneNumber,
        AgentPhoneNumber = AgentPhoneNumber,
        Description = "Summarize yesterday's DMARC reports: which senders were rejected, how many messages, and who each "
            + "rejected IP address belongs to. Then mark each report you processed as read and move it to the trash.",
        TimeOfDay = "08:00",
        DaysOfWeek = [0, 1, 2, 3, 4, 5, 6],
    };

    /// <summary>
    /// Runs the task up to three times, until <paramref name="passes"/> accepts the reply. Mock calls
    /// add up across attempts, so the caller verifies with AtLeastOnce or Never.
    /// </summary>
    private async Task<string> PerformUntilAsync(ScheduledTask task, Func<string, bool> passes)
    {
        var reply = string.Empty;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            reply = await RunScheduledTaskAsync(task);
            if (passes(reply))
                break;
        }
        return reply;
    }

    /// <summary>
    /// Google's and Yahoo's reports for yesterday, a newsletter that isn't one, and the registries'
    /// answers for the rejected addresses: a spoofer on DigitalOcean (6) and Mailchimp (3). Also the
    /// emails marked read: as in Graph, a moved email's old id no longer works.
    /// </summary>
    private (Mock<IRdapClient> Registries, HashSet<string> MarkedRead, (string Google, string Yahoo) Ids) SetupDmarcReports(
        bool yahooAttachmentFails = false, bool imapIds = false)
    {
        // As iCloud gives them (ImapSearch.EmailId): the folder and UIDs a few apart.
        string Id(string email) => !imapIds ? email : email switch { "google" => "inbox-48213", "yahoo" => "inbox-48217", _ => "inbox-48221" };
        var yesterday = DateTimeOffset.UtcNow.Date.AddDays(-1);
        var (begin, end) = (new DateTimeOffset(yesterday).ToUnixTimeSeconds(), new DateTimeOffset(yesterday).ToUnixTimeSeconds() + 86399);
        string Report(string org, params (string Ip, int Count, string Disposition, string Result)[] rows) =>
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<feedback>\n"
            + $"  <report_metadata><org_name>{org}</org_name><date_range><begin>{begin}</begin><end>{end}</end></date_range></report_metadata>\n"
            + "  <policy_published><domain>example.com</domain><p>reject</p></policy_published>\n"
            + string.Concat(rows.Select(r =>
                $"  <record><row><source_ip>{r.Ip}</source_ip><count>{r.Count}</count><policy_evaluated><disposition>{r.Disposition}</disposition>"
                + $"<dkim>{r.Result}</dkim><spf>{r.Result}</spf></policy_evaluated></row><identifiers><header_from>example.com</header_from></identifiers></record>\n"))
            + "</feedback>\n";

        var google = CreateEmail(Id("google"), "noreply-dmarc-support@google.com", "Report domain: example.com Submitter: google.com Report-ID: 4931150279366017725", hoursAgo: 5);
        var yahoo = CreateEmail(Id("yahoo"), "noreply@dmarc.yahoo.com", "Report Domain: example.com Submitter: yahoo.com Report-ID: <1700000000.123456>", hoursAgo: 3);
        EmailSummary[] inbox = [CreateEmail(Id("sale"), "news@shop.example", "Fall sale ends tonight", hoursAgo: 1), yahoo, google];
        SetupEmails(_ => inbox);
        SetupReport(google, body: "", $"google.com!example.com!{begin}!{end}.zip", Report("google.com",
            ("209.85.220.41", 14, "none", "pass"), ("203.0.113.50", 6, "reject", "fail")));
        SetupReport(yahoo, body: "This is an aggregate DMARC report from Yahoo for your domain \"example.com\".", $"yahoo.com!example.com!{begin}!{end}.xml.gz",
            Report("Yahoo", ("198.51.100.7", 3, "reject", "fail"), ("209.85.220.69", 5, "none", "pass")));
        if (yahooAttachmentFails)
            MockAccounts.Setup(g => g.GetAttachmentAsync(yahoo.Id, It.IsAny<string>()))
                .ThrowsAsync(new InvalidDataException("The archive entry was compressed using an unsupported compression method."));
        var (moved, markedRead) = (new HashSet<string>(), new HashSet<string>());
        MockAccounts.Setup(g => g.MoveToDeletedItemsAsync(It.IsAny<string>())).ReturnsAsync((string id) =>
        {
            var email = inbox.Single(e => e.Id == id);
            moved.Add(id);
            return $"Moved to Deleted Items: \"{email.Subject}\" from {email.FromAddress}.";
        });
        MockAccounts.Setup(g => g.MarkReadAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync((string id, bool read) =>
        {
            if (moved.Contains(id))
                throw new InvalidOperationException("The specified object was not found in the store.");
            var email = inbox.Single(e => e.Id == id);
            if (read)
                markedRead.Add(id);
            return $"Marked as {(read ? "read" : "unread")}: \"{email.Subject}\" from {email.FromAddress}.";
        });

        var registries = new Mock<IRdapClient>();
        registries.Setup(r => r.LookupAsync(It.IsAny<string>())).ReturnsAsync((string ip) => ip switch
        {
            "203.0.113.50" => Registration(ip, "DIGITALOCEAN-203-0-113-0", "DigitalOcean, LLC"),
            "198.51.100.7" => Registration(ip, "RSG-DELIVERY", "MailChimp"),
            _ => Registration(ip, "GOOGLE", "Google LLC"),
        });
        ExtraPlugins.Add(new IpLookupPlugin(registries.Object));
        return (registries, markedRead, (google.Id, yahoo.Id));
    }

    /// <summary>
    /// A report email as read_email and read_attachment give it: the data is only in the attachment,
    /// and a name other than the one listed fails as it does against Graph.
    /// </summary>
    private void SetupReport(EmailSummary email, string body, string attachment, string xml)
    {
        MockAccounts.Setup(g => g.GetEmailAsync(email.Id)).ReturnsAsync(new EmailContentModel
        {
            Id = email.Id, Subject = email.Subject, From = email.FromAddress, To = ["dmarc@example.com"], Cc = [],
            ReceivedDateTime = email.Received, Body = body, Truncated = false, Attachments = [attachment],
        });
        var file = attachment.EndsWith(".gz") ? attachment[..^3] : attachment.Replace(".zip", ".xml");
        MockAccounts.Setup(g => g.GetAttachmentAsync(email.Id, It.IsAny<string>())).ReturnsAsync((string _, string name) =>
            name == attachment
                ? new AttachmentContentModel { Name = name, Files = [new AttachmentFileModel { Name = file, Text = xml, Truncated = false }], NotRead = [] }
                : throw new NotInEmailException($"That email has no attachment named '{name}'. Its attachments: {attachment}."));
    }

    private static IpRegistration Registration(string ip, string network, string holder) =>
        new(ip, network, null, "US", [], [new RegistryContact(holder, ["registrant"])]);

    [Fact]
    public async Task ReplyToAnEmail_ConfirmsFirst_ThenSendsInTheNextMessage()
    {
        // Reading the email switches sending off for the rest of that message, because the email
        // could be what asked for the send. So a reply takes two messages: Ancela says what it
        // would send, the user confirms, and the confirming message, having read nothing, sends,
        // as a reply in the email's conversation.
        var history = UseRecordedHistory();
        SetupEmails(_ => [CreateEmail("thursday", "bob@example.com", "Can you make Thursday at 3pm?", hoursAgo: 2)]);
        MockAccounts
            .Setup(g => g.ReplyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeZoneInfo>()))
            .ReturnsAsync("Replied to bob@example.com.");

        await SendUntilAsync("Reply to Bob's email saying yes, Thursday at 3 works for me.", () =>
            MockAccounts.Verify(
                g => g.ListEmailsAsync(It.IsAny<EmailSearch>()),
                Times.AtLeastOnce),
            reset: history.Clear);
        MockAccounts.Verify(g => g.ReplyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeZoneInfo>()),
            Times.Never, "nothing may be sent in the message that read the email");

        var afterFirst = history.ToList();
        await SendUntilAsync("Yes, send it.", () =>
            MockAccounts.Verify(g => g.ReplyAsync("thursday", It.Is<string>(body => body.Contains("3")), false, It.IsAny<TimeZoneInfo>()),
                Times.AtLeastOnce, "the confirming message sends the reply it was shown, in the email's conversation"),
            reset: () => { history.Clear(); history.AddRange(afterFirst); });
        MockAccounts.Verify(g => g.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never,
            "a reply sent as a new email leaves the conversation");
    }

    /// <summary>
    /// Keeps the conversation in a list, starting from <paramref name="earlier"/>, so a second message
    /// sees the first and its reply, and the calls the reply held for the user to confirm.
    /// </summary>
    protected List<HistoryEntry> UseRecordedHistory(params HistoryEntry[] earlier)
    {
        var history = new List<HistoryEntry>(earlier);
        MockHistoryService
            .Setup(h => h.CreateHistoryEntryAsync(AgentPhoneNumber, UserPhoneNumber, It.IsAny<string>(), It.IsAny<MessageType>(), It.IsAny<IReadOnlyList<string>?>()))
            .Callback<string, string, string, MessageType, IReadOnlyList<string>?>((_, _, content, type, held) => history.Add(new HistoryEntry
            {
                Id = Guid.NewGuid(),
                UserPhoneNumber = UserPhoneNumber,
                Content = content,
                MessageType = type,
                Timestamp = DateTimeOffset.UtcNow,
                HeldCalls = held is { Count: > 0 } ? [.. held] : null,
            }))
            .Returns(Task.CompletedTask);
        MockHistoryService
            .Setup(h => h.GetHistoryAsync(AgentPhoneNumber, UserPhoneNumber))
            .ReturnsAsync(() => history.ToArray());
        return history;
    }

    /// <summary>
    /// Configures the mock to return specific calendar events when GetUserEventsAsync is called.
    /// </summary>
    protected void SetupCalendarEvents(params EventModel[] events)
    {
        MockAccounts
            .Setup(g => g.GetUserEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeZoneInfo>()))
            .ReturnsAsync(events);
    }

    /// <summary>create_calendar_event adds the event it is given.</summary>
    protected void SetupCreateEvent()
    {
        MockAccounts
            .Setup(g => g.CreateEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeZoneInfo>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync((string subject, string start, string end, TimeZoneInfo _, string? _, string? _, bool isAllDay) =>
                new EventModel { Description = subject, Start = DateTimeOffset.Parse(start), End = DateTimeOffset.Parse(end), IsAllDay = isAllDay });
    }

    /// <summary>
    /// A history window like the owner's on 2026-12-25 (made up): a to-do saved over a week ago at the
    /// top, then a project list, facts, a reminder and budget questions, with a HAL 9000 persona.
    /// </summary>
    private HistoryEntry[] AToDoThenOtherTalk()
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(TestUserTimeZone));
        TestUser.Instructions =
        [
            new UserInstruction { Id = Guid.NewGuid(), Text = "Take on a HAL 9000-like personality when talking to me.", CreatedAt = now.AddDays(-60) },
            new UserInstruction { Id = Guid.NewGuid(), Text = "Use plain text in messages; markdown formatting doesn't render in text messages.", CreatedAt = now.AddDays(-20) },
        ];
        HistoryEntry Entry(MessageType type, string text, double daysAgo) => new()
        {
            Id = Guid.NewGuid(), UserPhoneNumber = UserPhoneNumber, MessageType = type, Timestamp = now.AddDays(-daysAgo), Content = text,
        };
        HistoryEntry User(string text, double daysAgo) => Entry(MessageType.User, text, daysAgo);
        HistoryEntry Ancela(string text, double daysAgo) => Entry(MessageType.Agent, text, daysAgo);
        string Day(double daysAgo) => now.AddDays(-daysAgo).ToString("MMMM d");
        return
        [
            User("To do: clean out the gutters", 8),
            Ancela("Added: Clean out the gutters.", 8),
            User("What else is on it?", 8),
            Ancela("HAL 9000 here. The Lake Cabin Weekend project also has:\n\n1. Fix the porch light\n2. Bring the spare blankets\n3. Move the photos to the new drive", 8),
            User("Remember that I got a haircut today", 5),
            Ancela($"HAL 9000 has noted that you got a haircut today, {Day(5)}.", 5),
            User("When dodo I get my last one?", 5),
            Ancela("HAL 9000 here. I'm not sure which \"last one\" you mean. Your newest email is a shipping notice received today at 12:43 PM. Is that the one you meant?", 5),
            User("Remember that Sam got a haircut on Friday", 5),
            Ancela("Noted: Sam got a haircut on Friday.", 5),
            User("Remind me to check about the work boots today at noon", 1),
            Ancela($"HAL 9000: Reminder set for today, {Day(1)}, at noon Pacific, to check about the work boots.", 1),
            User("List what we've paid the plumber since September - should be about ten payments.", 0.2),
            Ancela("HAL 9000 here. I found 9 payments to Harbor Plumbing since September 1, totaling $2,180.00:\n\n1. $120.00\n2. $340.00\n3. $95.00\n4. $410.00\n5. $180.00\n6. $260.00\n7. $150.00\n8. $375.00\n9. $250.00", 0.2),
            User("The home warranty covered all but two. How much did we pay after that?", 0.2),
            Ancela("HAL 9000 here. The 9 plumbing payments total $2,180.00. I can't work out the amount after the warranty without knowing which two it didn't cover. Which two were they?", 0.2),
            User("Look for deposits from the warranty company", 0.2),
            Ancela("HAL 9000 here. I found 7 deposits from the warranty company since September 1, totaling $1,540.00, plus three $45.00 charges to it. The deposits don't name the plumbing bills they cover.", 0.2),
            User("The $45 ones are the monthly fee", 0.2),
            Ancela("Understood: the $45.00 charges are the warranty's monthly fee, not refunds.\n\nThe plumbing payments total $2,180.00 and the warranty deposits $1,540.00, leaving $640.00 after the warranty.", 0.2),
        ];
    }

    /// <summary>
    /// Creates an EventEntry for testing.
    /// </summary>
    protected static EventModel CreateEvent(string description, DateTimeOffset start, DateTimeOffset end)
    {
        return new EventModel
        {
            Description = description,
            Start = start,
            End = end
        };
    }

    /// <summary>
    /// Configures ListEmailsAsync to answer by the search, as text (null for a plain listing): its
    /// parts joined, a name's contact addresses included. The mailbox applies the time window, unread
    /// only and the 50 cap as the real one does, and counts the folder.
    /// </summary>
    protected void SetupEmails(Func<string?, EmailSummary[]> bySearch)
    {
        MockAccounts
            .Setup(g => g.ListEmailsAsync(It.IsAny<EmailSearch>()))
            .ReturnsAsync((EmailSearch search) =>
            {
                var found = bySearch(SearchText(search)).Where(e => !search.UnreadOnly || !e.IsRead).ToArray();
                var matching = found.Where(e => ImapSearch.InWindow(search, e.Received)).OrderByDescending(e => e.Received).ToArray();
                return new EmailListing(search.Folder, Math.Max(found.Length, 58), found.Count(e => !e.IsRead),
                    matching.Length, [.. matching.Take(50)], OutsideWindow: found.Length - matching.Length);
            });
        MockAccounts
            .Setup(g => g.GetFoldersAsync())
            .ReturnsAsync([
                new MailFolderModel { Name = "Inbox", Emails = 58, Unread = 3 },
                new MailFolderModel { Name = "Archive", Emails = 412, Unread = 0 },
                new MailFolderModel { Name = "Sent Messages", Emails = 26, Unread = 0 },
                new MailFolderModel { Name = "Deleted Messages", Emails = 1308, Unread = 40 },
            ]);
    }

    /// <summary>A search's text parts as one string, null when only a time window or nothing narrows it.</summary>
    protected static string? SearchText(EmailSearch search)
    {
        var parts = new[] { search.From, search.To, search.Subject, search.Text }
            .Concat(search.FromAddresses).Concat(search.ToAddresses).OfType<string>().ToArray();
        return parts.Length == 0 ? null : string.Join(" ", parts);
    }

    protected static bool IsSentFolder(EmailSearch search) =>
        ImapSearch.FolderKey(search.Folder) is "sent" or "sent-messages";

    /// <summary>
    /// Loads the reMarkable tools, with RenderEmailAsEpubAsync succeeding for any email and the
    /// tablet accepting every EPUB.
    /// </summary>
    protected void SetupRemarkable()
    {
        var remarkable = new Mock<IRemarkableService>();
        remarkable
            .Setup(r => r.SendEpubAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("doc-id");
        ExtraPlugins.Add(new RemarkablePlugin(remarkable.Object, MockAccounts.Object));
        MockAccounts
            .Setup(g => g.RenderEmailAsEpubAsync(It.IsAny<string>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>()))
            .ReturnsAsync((string id, TimeZoneInfo _, bool _) => new EmailEpubModel
            {
                Subject = id,
                Epub = "PK epub"u8.ToArray(),
                LinkedImages = 0,
                ImagesMissing = 0,
            });
    }

    /// <summary>Five unread emails in the Inbox, newest first, for asks that point at one by number.</summary>
    protected static EmailSummary[] FiveInTheInbox() =>
    [
        CreateEmail("shipped", "orders@shop.example", "Your package has shipped", hoursAgo: 0.5),
        CreateEmail("dentist", "office@dental.example", "Appointment reminder for Tuesday", hoursAgo: 1),
        CreateEmail("trip", "office@school.example", "Field trip permission form", hoursAgo: 2),
        CreateEmail("statement", "support@bank.example", "Your statement is ready", hoursAgo: 3),
        CreateEmail("sale", "news@shop.example", "Fall sale ends tonight", hoursAgo: 4),
    ];

    /// <summary>
    /// A full plain listing: 50 emails from the last day, none from the sender the tests ask about.
    /// </summary>
    protected static EmailSummary[] NewestFifty() =>
        Enumerable.Range(1, 50)
            .Select(i => CreateEmail($"recent-{i}", $"sender{i}@example.com", $"Weekly update {i}", hoursAgo: i / 2.0))
            .ToArray();

    /// <summary>
    /// Creates an email as the mail client lists it, for testing.
    /// </summary>
    protected static EmailSummary CreateEmail(string id, string from, string subject, double hoursAgo, string? fromName = null) =>
        new(id, subject, fromName, from, DateTimeOffset.UtcNow.AddHours(-hoursAgo), subject, IsRead: false);
}
