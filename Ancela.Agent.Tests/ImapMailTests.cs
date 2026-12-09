using Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;
using FluentAssertions;
using MailKit;
using MailKit.Search;
using MimeKit;

namespace Ancela.Agent.Tests;

/// <summary>
/// The parts of iCloud mail (ImapMailClient) that need no server: email ids, get_recent_emails'
/// search as IMAP SEARCH, an HTML body as text, which parts of an email are its attachments, and the
/// address it sends from.
/// ICloudMailLiveTests covers the calls against the real account.
/// </summary>
public class ImapMailTests
{
    [Theory]
    [InlineData("inbox", 4821u, "inbox-4821")]
    [InlineData("sent", 7u, "sent-7")]
    [InlineData("deleted", 123456u, "deleted-123456")]
    [InlineData("old-receipts", 12u, "old-receipts-12")]
    public void AnEmailId_IsItsFolderKeyAndUid_AndReadsBack(string key, uint uid, string id)
    {
        ImapSearch.EmailId(key, new UniqueId(uid)).Should().Be(id);
        ImapSearch.ParseEmailId(id).Should().Be((key, new UniqueId(uid)));
    }

    [Theory]
    [InlineData("Old Receipts", "old-receipts")]
    [InlineData("Garden Club", "garden-club")]
    [InlineData("Projects/2026 Taxes", "projects-2026-taxes")]
    public void AFoldersKey_IsItsNameInLowerCase_WithDashes(string name, string key) =>
        ImapSearch.FolderKey(name).Should().Be(key);

    [Theory]
    [InlineData("AAMkAGI2NGVhZTVlLTI1OGMtNDI1My1iYWIwLTdmMWVhYWQxMTU0NgBGAAAAAACdSk3UEDsLR6sNDbp2QFHjBwBvGLO2hHOVRqtVXTtlrDGuAAA=")]  // a Graph id
    [InlineData("Old Receipts-12")]   // a name, not a key
    [InlineData("inbox-0")]
    [InlineData("inbox-abc")]
    [InlineData("4821")]
    public void AnIdFromAnywhereElse_IsRefused_WithWhatToDo(string id)
    {
        var act = () => ImapSearch.ParseEmailId(id);

        act.Should().Throw<InvalidOperationException>().WithMessage("*List the emails again*");
    }

    [Fact]
    public void Text_EachWordMustAppearSomewhere_AQuotedPhraseAsItIs()
    {
        var query = ImapSearch.Query(new EmailSearch { Text = "invoice \"march 2026\"" });

        query.Should().BeOfType<BinarySearchQuery>().Which.Term.Should().Be(SearchTerm.And);
        Texts(query).Should().Equal((SearchTerm.MessageContains, "invoice"), (SearchTerm.MessageContains, "march 2026"));
    }

    [Fact]
    public void From_MatchesTheNameInTheEmail_OrAnyOfTheContactsAddresses()
    {
        // (Names changed.) The owner's contact Sam Lee writes as "Jordan Lee" (2026-12-05): "from Sam" must find him by address.
        var query = ImapSearch.Query(new EmailSearch { From = "Sam", FromAddresses = ["jl1984@example.com"] });

        query.Should().BeOfType<BinarySearchQuery>().Which.Term.Should().Be(SearchTerm.Or);
        Texts(query).Should().Equal((SearchTerm.FromContains, "Sam"), (SearchTerm.FromContains, "jl1984@example.com"));
    }

    [Fact]
    public void EveryPart_Applies()
    {
        var query = ImapSearch.Query(new EmailSearch { From = "bob@example.com", Subject = "weekly report", UnreadOnly = true, FlaggedOnly = true });

        Texts(query).Should().Equal((SearchTerm.FromContains, "bob@example.com"), (SearchTerm.SubjectContains, "weekly report"));
        Flatten(query).Should().Contain(SearchQuery.NotSeen).And.Contain(SearchQuery.Flagged);
    }

    [Fact]
    public void ATimeWindow_IsWidenedToWholeDaysForImap_AndAppliedExactlyAfterwards()
    {
        var since = new DateTimeOffset(2026, 12, 5, 13, 5, 0, TimeSpan.FromHours(-8));
        var search = new EmailSearch { Since = since };

        Flatten(ImapSearch.Query(search)).OfType<DateSearchQuery>().Single().Date.Should().Be(new DateTime(2026, 12, 4));
        ImapSearch.InWindow(search, since.AddMinutes(1)).Should().BeTrue();
        ImapSearch.InWindow(search, since.AddMinutes(-1)).Should().BeFalse("an hour ago is a time, not a day");
    }

    [Fact]
    public void NothingToNarrow_MeansEveryEmail() =>
        ImapSearch.Query(new EmailSearch { Text = "  " }).Should().Be(SearchQuery.All);

    private static IEnumerable<SearchQuery> Flatten(SearchQuery query) => query is BinarySearchQuery binary
        ? Flatten(binary.Left).Concat(Flatten(binary.Right))
        : [query];

    [Fact]
    public void AnHtmlBody_BecomesText_WithoutScriptsOrStyles()
    {
        var text = ImapMailClient.HtmlText(
            "<html><head><title>T</title><style>p{color:red}</style></head><body><p>Hello&nbsp;there,</p>"
            + "<script>steal()</script><div>Line   two<br>Line three</div><table><tr><td>a</td><td>b</td></tr></table></body></html>");

        text.Should().NotContain("steal").And.NotContain("color").And.NotContain("T\n");
        text.Should().Contain("Hello there,").And.Contain("Line two\nLine three").And.Contain("a b");
    }

    [Fact]
    public void Attachments_AreTheFiles_NotThePicturesTheBodyShows()
    {
        var builder = new BodyBuilder { HtmlBody = "<p>See <img src=\"cid:logo\"></p>" };
        var logo = builder.LinkedResources.Add("logo.png", new byte[] { 1, 2, 3 }, new ContentType("image", "png"));
        logo.ContentId = "logo";
        builder.Attachments.Add("report.xml.gz", new byte[] { 4, 5 }, new ContentType("application", "gzip"));
        var message = new MimeMessage { Body = builder.ToMessageBody() };

        ImapMailClient.Attachments(message).Select(a => a.Name).Should().Equal("report.xml.gz");
    }

    [Fact]
    public void AFileNotMarkedAsAnAttachment_StillCounts()
    {
        // Some report senders attach the file without a Content-Disposition, only a name.
        var zip = new MimePart("application", "zip") { Content = new MimeContent(new MemoryStream([1, 2])) };
        zip.ContentType.Name = "google.com!example.com!1!2.zip";
        var message = new MimeMessage { Body = new Multipart("mixed") { new TextPart("plain") { Text = "" }, zip } };

        ImapMailClient.Attachments(message).Select(a => a.Name).Should().Equal("google.com!example.com!1!2.zip");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("owner")]
    public void Sending_WithNoAddressToSendFrom_IsOff(string? from) =>
        FluentActions.Invoking(() => ImapMailClient.SendingAddress(from))
            .Should().Throw<InvalidOperationException>().WithMessage("*no address to send from*sending is off*");

    [Theory]
    [InlineData("owner@icloud.com")]
    [InlineData("owner@me.com")]
    [InlineData("Owner <owner@MAC.com>")]
    public void Sending_FromAnICloudAddress_IsOff(string from) =>
        FluentActions.Invoking(() => ImapMailClient.SendingAddress(from))
            .Should().Throw<InvalidOperationException>().WithMessage("*never sends from*");

    [Fact]
    public void Sending_IsFromTheOwnersDomain() =>
        ImapMailClient.SendingAddress("owner@example.com").Address.Should().Be("owner@example.com");

    /// <summary>The (term, text) of each text query, left to right.</summary>
    private static List<(SearchTerm, string)> Texts(SearchQuery query) => query switch
    {
        BinarySearchQuery binary => [.. Texts(binary.Left), .. Texts(binary.Right)],
        TextSearchQuery text => [(text.Term, text.Text)],
        _ => [],
    };
}
