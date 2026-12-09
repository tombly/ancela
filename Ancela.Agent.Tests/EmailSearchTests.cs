using Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;
using FluentAssertions;
using Microsoft.SemanticKernel;
using Moq;

namespace Ancela.Agent.Tests;

/// <summary>
/// get_recent_emails as the plugin shapes it around the mail client, from the owner's three failed
/// asks on 2026-12-05 (names changed): "Anything from Sam?" (his contact's address writes as "Jordan Lee"), "Any
/// new email in the last hour?" (no time window, so the model searched for the words "newest
/// emails") and "How many emails are in my inbox?" (the 50 cap, read as the count).
/// ImapMailTests covers the search as IMAP SEARCH, ICloudMailLiveTests the real one.
/// </summary>
public class EmailSearchTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static readonly ContactModel Sam = new()
    {
        DisplayName = "Sam Lee",
        EmailAddresses = ["jl1984@example.com"],
        Phones = [],
        CompanyName = "",
        JobTitle = "",
    };

    [Fact]
    public async Task AName_AlsoFindsTheAddressesOfContactsWithThatName()
    {
        var (kernel, mail, _) = Build();

        await Invoke(kernel, new() { ["from"] = "Sam" });

        mail.Verify(m => m.ListEmailsAsync(It.Is<EmailSearch>(s =>
            s.From == "Sam" && s.FromAddresses.SequenceEqual(new[] { "jl1984@example.com" }))));
    }

    [Theory]
    [InlineData("Sam", true)]
    [InlineData("sam lee", true)]
    [InlineData("Lee", true)]
    [InlineData("Samantha", false)]
    [InlineData("Bob", false)]
    [InlineData("jl1984@example.com", false)]   // an address is searched as it is
    public void AContactMatches_WhenEachWordStartsAWordOfTheirName(string name, bool matches) =>
        ICloudPlugin.AddressesOf(name, [Sam]).Any().Should().Be(matches);

    [Fact]
    public async Task ASender_IsNamedAsTheUsersContacts_WithTheNameTheEmailGives()
    {
        var (kernel, _, _) = Build(emails: [Summary("inbox-1", "Jordan Lee", "jl1984@example.com")]);

        var result = await Invoke(kernel, new());

        result.Emails.Single().From.Should().Be("Sam Lee <jl1984@example.com>");
        result.Emails.Single().FromNameInEmail.Should().Be("Jordan Lee");
    }

    [Fact]
    public async Task Since_IsOnTheUsersClock_AndTimesComeBackOnIt()
    {
        var received = new DateTimeOffset(2026, 12, 5, 20, 32, 47, TimeSpan.Zero);
        var (kernel, mail, _) = Build(emails: [Summary("inbox-1", "Bob", "bob@example.com", received)]);

        var result = await Invoke(kernel, new() { ["since"] = "2026-12-05T13:05" });

        mail.Verify(m => m.ListEmailsAsync(It.Is<EmailSearch>(s =>
            s.Since == new DateTimeOffset(2026, 12, 5, 13, 5, 0, TimeSpan.FromHours(-8)))));
        result.Emails.Single().Received.Should().Be(received);
        result.Emails.Single().Received.Offset.Should().Be(TimeSpan.FromHours(-8), because: "it is shown on the user's clock");
        result.Searched.Should().Be("since 2026-12-05 13:05");
    }

    [Fact]
    public async Task ATimeThatIsntOne_IsRefused_WithTheFormat()
    {
        var (kernel, _, _) = Build();

        var call = () => Invoke(kernel, new() { ["since"] = "newest" });

        (await call.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("yyyy-MM-ddTHH:mm");
    }

    [Fact]
    public async Task TheResult_CountsTheFolder_AndSaysWhenItShowsOnlyTheNewest()
    {
        var emails = Enumerable.Range(1, 50).Select(i => Summary($"inbox-{i}", "Bob", "bob@example.com")).ToList();
        var (kernel, _, _) = Build(emails: emails, total: 312, unread: 12, matching: 312);

        var result = await Invoke(kernel, new());

        result.EmailsInFolder.Should().Be(312);
        result.UnreadInFolder.Should().Be(12);
        result.Matching.Should().Be(312);
        result.Note.Should().Contain("newest 50 of 312");
        result.Searched.Should().StartWith("everything");
    }

    [Fact]
    public async Task ATimeWindow_SaysHowManyEmailsItLeftOut()
    {
        // Asked for yesterday's DMARC reports, the model listed what arrived yesterday; the reports
        // arrived the morning after (2026-12-05, in a test). A window must not hide emails unseen.
        var mail = new Mock<IMailClient>();
        mail.Setup(m => m.ListEmailsAsync(It.IsAny<EmailSearch>())).ReturnsAsync(new EmailListing("Inbox", 58, 3, 0, [], OutsideWindow: 2));
        var plugins = new KernelPluginCollection();
        plugins.AddFromObject(new ICloudPlugin(Mock.Of<ICalendarClient>(), mail.Object, Mock.Of<IContactsClient>()));
        var kernel = new Kernel(plugins: plugins);

        var result = await Invoke(kernel, new() { ["text"] = "DMARC", ["since"] = "2026-12-04T00:00", ["before"] = "2026-12-05T00:00" });

        result.Note.Should().Contain("2 more emails match everything else but arrived outside this time window");
    }

    [Fact]
    public async Task WhenTheContactsCantBeRead_TheListingStillComes_AndSaysSo()
    {
        var (kernel, mail, contacts) = Build(emails: [Summary("inbox-1", "Jordan Lee", "jl1984@example.com")]);
        contacts.Setup(c => c.GetUserContactsAsync(It.IsAny<int>())).ThrowsAsync(new HttpRequestException("CardDAV timed out"));

        var result = await Invoke(kernel, new() { ["from"] = "Sam" });

        result.Emails.Single().From.Should().Be("Jordan Lee <jl1984@example.com>");
        result.Note.Should().Contain("contacts couldn't be read").And.Contain("CardDAV timed out");
        mail.Verify(m => m.ListEmailsAsync(It.Is<EmailSearch>(s => s.From == "Sam" && s.FromAddresses.Count == 0)));
    }

    [Fact]
    public void GetRecentEmails_TakesEachPartOfASearchSeparately()
    {
        // One search string invited "newest emails" as words to find (2026-12-05).
        var (kernel, _, _) = Build();

        kernel.Plugins["ICloudPlugin"]["get_recent_emails"].Metadata.Parameters.Select(p => p.Name)
            .Should().Equal("folder", "from", "to", "subject", "text", "since", "before", "unreadOnly", "flaggedOnly");
    }

    private static EmailSummary Summary(string id, string? name, string address, DateTimeOffset? received = null) =>
        new(id, "Hello", name, address, received ?? DateTimeOffset.UtcNow, "Hi", IsRead: false);

    private static async Task<EmailListModel> Invoke(Kernel kernel, KernelArguments arguments) =>
        (await kernel.InvokeAsync(kernel.Plugins["ICloudPlugin"]["get_recent_emails"], arguments)).GetValue<EmailListModel>()!;

    private static (Kernel Kernel, Mock<IMailClient> Mail, Mock<IContactsClient> Contacts) Build(
        IReadOnlyList<EmailSummary>? emails = null, int total = 58, int unread = 3, int? matching = null)
    {
        emails ??= [];
        var mail = new Mock<IMailClient>();
        mail.Setup(m => m.ListEmailsAsync(It.IsAny<EmailSearch>()))
            .ReturnsAsync((EmailSearch s) => new EmailListing(s.Folder, total, unread, matching ?? emails.Count, emails));
        var contacts = new Mock<IContactsClient>();
        contacts.Setup(c => c.GetUserContactsAsync(It.IsAny<int>())).ReturnsAsync([Sam]);
        var plugins = new KernelPluginCollection();
        plugins.AddFromObject(new ICloudPlugin(Mock.Of<ICalendarClient>(), mail.Object, contacts.Object));
        var kernel = new Kernel(plugins: plugins);
        kernel.Data["userTimeZone"] = Pacific.Id;
        return (kernel, mail, contacts);
    }
}
