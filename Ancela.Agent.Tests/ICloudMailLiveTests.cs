using System.Diagnostics;
using Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;
using FluentAssertions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using MimeKit;
using Xunit.Abstractions;

namespace Ancela.Agent.Tests;

/// <summary>
/// Live diagnostic for iCloud mail (ImapMailClient) against the owner's account. Excluded from normal
/// runs (Integration trait) and skips unless Parameters:icloud-username and icloud-app-password are
/// in user secrets:
///   dotnet test --filter "FullyQualifiedName~ICloudMailLiveTests"
/// Each test puts its own email in the Inbox (IMAP APPEND: nothing is sent) and afterwards deletes it,
/// and only it, for good, from wherever it ended up. Prints no content of any other email.
/// Sending is tried only with ANCELA_LIVE_SEND=1 (and Parameters:icloud-from-address), and goes from
/// and to the owner's own domain address.
/// </summary>
[Trait("Category", "Integration")]
public class ICloudMailLiveTests(ITestOutputHelper _output) : IAsyncLifetime
{
    private static readonly TimeSpan SearchWait = TimeSpan.FromSeconds(90);

    private readonly string _token = $"z{Guid.NewGuid():N}"[..13];
    private string Subject => $"Ancela live test {_token}";
    private (string User, string Password)? _account;
    private string? _from;
    private ImapMailClient? _client;

    public Task InitializeAsync()
    {
        var config = new ConfigurationBuilder().AddUserSecrets<ICloudMailLiveTests>().AddEnvironmentVariables().Build();
        if (config["Parameters:icloud-username"] is { Length: > 0 } user && config["Parameters:icloud-app-password"] is { Length: > 0 } password)
        {
            _account = (user, password);
            Environment.SetEnvironmentVariable("ICLOUD_USERNAME", user);
            Environment.SetEnvironmentVariable("ICLOUD_APP_PASSWORD", password);
            _from = config["Parameters:icloud-from-address"];
            Environment.SetEnvironmentVariable("ICLOUD_FROM_ADDRESS", _from);
            _client = new ImapMailClient(new LinkedImageFetcher());
        }
        return Task.CompletedTask;
    }


    [Fact]
    public async Task AWordInTheBody_FindsTheEmail_AndSoDoesItsSender()
    {
        if (await AppendAsync() is not { } client) return;

        var (byBody, waited) = await FindAsync(client, new EmailSearch { Text = $"{_token}body" });
        _output.WriteLine($"found by a body word after {waited.TotalSeconds:0} s");
        byBody.Should().ContainSingle(e => e.Subject == Subject);
        byBody[0].Preview.Should().Contain($"{_token}body", because: "the preview is the start of the body");
        byBody[0].IsRead.Should().BeFalse();

        (await client.ListEmailsAsync(new EmailSearch { From = "ancela-test@example.com" })).Emails.Should().Contain(e => e.Subject == Subject);
        var newest = await client.ListEmailsAsync(new EmailSearch());
        newest.Emails.Should().Contain(e => e.Subject == Subject, because: "a plain listing has the newest 50");
        newest.EmailsInFolder.Should().BeGreaterThanOrEqualTo(newest.Matching, because: "it counts the whole folder");
        newest.UnreadInFolder.Should().BeGreaterThan(0, because: "the test's email is unread");

        (await client.ListEmailsAsync(new EmailSearch { Subject = Subject, Since = DateTimeOffset.UtcNow.AddMinutes(-10) }))
            .Emails.Should().ContainSingle(because: "it arrived in the last ten minutes");
        (await client.ListEmailsAsync(new EmailSearch { Subject = Subject, Since = DateTimeOffset.UtcNow.AddMinutes(10) }))
            .Matching.Should().Be(0, because: "a time window is applied to the minute, not the day");
    }

    [Fact]
    public async Task Folders_AreEveryOneTheOwnerHas_WithCounts_AndAnyCanBeListed()
    {
        if (_client is null) return;

        var folders = await _client.GetFoldersAsync();
        _output.WriteLine(string.Join(", ", folders.Select(f => $"{f.Name} {f.Emails}/{f.Unread}")));
        folders[0].Name.Should().Be("Inbox");
        folders.Should().Contain(f => f.Name == "Sent Messages").And.Contain(f => f.Name == "Deleted Messages");

        // Every folder lists by the name list_mail_folders gives it, and its ids read back.
        foreach (var folder in folders)
        {
            var listing = await _client.ListEmailsAsync(new EmailSearch { Folder = folder.Name });
            listing.EmailsInFolder.Should().Be(folder.Emails, because: $"{folder.Name} counts the same either way");
            listing.Emails.Select(e => ImapSearch.ParseEmailId(e.Id).FolderKey).Distinct().Should().HaveCountLessThanOrEqualTo(1);
        }
    }

    [Fact]
    public async Task ReadEmail_GivesTheWholeBody_AndReadAttachment_TheFile()
    {
        if (await AppendAsync() is not { } client) return;
        var id = (await FindAsync(client, new EmailSearch { Subject = Subject })).Emails.Single().Id;

        var email = await client.GetEmailAsync(id);
        email.Body.Should().Contain($"{_token}body").And.Contain("the last line");
        email.Attachments.Should().Equal($"notes-{_token}.csv");

        var attachment = await client.GetAttachmentAsync(id, $"notes-{_token}.csv");
        attachment.Files.Should().ContainSingle().Which.Text.Should().Contain("date,amount");

        (await client.ListEmailsAsync(new EmailSearch { Subject = Subject })).Emails.Single().IsRead
            .Should().BeFalse(because: "reading an email must not mark it read");
    }

    [Fact]
    public async Task MarkRead_AndTrash_KeepTheFlag_AndMoveIt()
    {
        if (await AppendAsync() is not { } client) return;
        var id = (await FindAsync(client, new EmailSearch { Subject = Subject })).Emails.Single().Id;

        (await client.MarkReadAsync(id, true)).Should().StartWith("Marked as read");
        (await client.MarkReadAsync(id, true)).Should().StartWith("That email is already marked as read");
        (await client.MarkReadAsync(id, false)).Should().StartWith("Marked as unread");
        (await client.MoveToDeletedItemsAsync(id)).Should().StartWith("Moved to Deleted Messages").And.Contain(Subject);

        (await client.ListEmailsAsync(new EmailSearch { Subject = Subject })).Emails.Should().BeEmpty();
        var (deleted, _) = await FindAsync(client, new EmailSearch { Folder = "Deleted", Subject = Subject });
        deleted.Should().ContainSingle().Which.IsRead.Should().BeFalse(because: "the move keeps the flag");
        deleted[0].Id.Should().StartWith("deleted-");
    }

    [Fact]
    public async Task Flag_AndMoveToArchive_AndTheNewIdWorks()
    {
        if (await AppendAsync() is not { } client) return;
        var id = (await FindAsync(client, new EmailSearch { Subject = Subject })).Emails.Single().Id;

        (await client.FlagAsync(id, true)).Should().StartWith("Flagged");
        (await client.FlagAsync(id, true)).Should().StartWith("That email is already flagged");
        (await client.ListEmailsAsync(new EmailSearch { Subject = Subject, FlaggedOnly = true }))
            .Emails.Should().ContainSingle().Which.IsFlagged.Should().BeTrue();

        var moved = await client.MoveAsync(id, "Archive");
        _output.WriteLine(moved.Replace(Subject, "(the test email)"));
        moved.Should().StartWith("Moved to Archive").And.Contain("Its id is now archive-", because: "UIDPLUS gives the new UID");
        var newId = moved[(moved.IndexOf("Its id is now ") + "Its id is now ".Length)..].TrimEnd('.');

        (await client.FlagAsync(newId, false)).Should().StartWith("Unflagged", because: "the id the move gave names the email");
        (await client.MoveAsync(newId, "Archive")).Should().StartWith("That email is already in Archive");
        (await client.ListEmailsAsync(new EmailSearch { Subject = Subject })).Emails.Should().BeEmpty(because: "it left the Inbox");
        (await FindAsync(client, new EmailSearch { Folder = "Archive", Subject = Subject })).Emails.Should().ContainSingle()
            .Which.IsFlagged.Should().BeFalse();
    }

    [Fact]
    public async Task Forward_SendsTheWholeEmail_WithItsAttachment()
    {
        if (_from is null || Environment.GetEnvironmentVariable("ANCELA_LIVE_SEND") != "1")
        {
            _output.WriteLine("Skipped: set ANCELA_LIVE_SEND=1 and Parameters:icloud-from-address to forward a test email to the owner's own address.");
            return;
        }
        if (await AppendAsync() is not { } client) return;
        var id = (await FindAsync(client, new EmailSearch { Subject = Subject })).Emails.Single().Id;

        (await client.ForwardAsync(id, _from, "Forwarded by ICloudMailLiveTests.", TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles")))
            .Should().StartWith($"Forwarded to {MailboxAddress.Parse(_from).Address}");

        // It arrives in the Inbox beside the test's own email, as Fwd: with the attachment.
        var clock = Stopwatch.StartNew();
        EmailSummary? forward = null;
        while (forward is null && clock.Elapsed < SearchWait)
        {
            forward = (await client.ListEmailsAsync(new EmailSearch { Subject = $"Fwd: {Subject}" })).Emails.FirstOrDefault();
            if (forward is null) await Task.Delay(TimeSpan.FromSeconds(3));
        }
        _output.WriteLine($"Delivered after {clock.Elapsed.TotalSeconds:0} s");
        forward.Should().NotBeNull();
        var email = await client.GetEmailAsync(forward!.Id);
        email.Body.Should().Contain("Forwarded by ICloudMailLiveTests.").And.Contain($"{_token}body");
        email.Attachments.Should().Contain($"notes-{_token}.csv");
    }

    [Fact]
    public async Task RenderEmail_PutsItsEmbeddedPictureInTheBook()
    {
        if (await AppendAsync() is not { } client) return;
        var id = (await FindAsync(client, new EmailSearch { Subject = Subject })).Emails.Single().Id;

        var book = await client.RenderEmailAsEpubAsync(id, TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"), includeLinkedImages: false);

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(book.Epub));
        using var reader = new StreamReader(zip.GetEntry("OEBPS/email.xhtml")!.Open());
        var page = await reader.ReadToEndAsync();
        page.Should().Contain(Subject).And.Contain("src=\"images/image1.png\"", because: "the cid: picture is a file in the book");
        zip.GetEntry("OEBPS/images/image1.png").Should().NotBeNull();
        book.ImagesMissing.Should().Be(0);
    }

    [Fact]
    public async Task Send_GoesOut_AndOneCopyLandsInSent()
    {
        if (_client is null || _from is null || Environment.GetEnvironmentVariable("ANCELA_LIVE_SEND") != "1")
        {
            _output.WriteLine("Skipped: set ANCELA_LIVE_SEND=1 and Parameters:icloud-from-address to send a test email to the owner's own address.");
            return;
        }

        var result = await _client.SendEmailAsync(_from, Subject, $"{_token}body sent by ICloudMailLiveTests.");

        result.Should().StartWith("Email sent successfully");
        var (sent, waited) = await FindAsync(_client, new EmailSearch { Folder = "Sent", Subject = Subject });
        _output.WriteLine($"Sent copies after {waited.TotalSeconds:0} s: {sent.Length}");
        // The copy delivered to the Inbox shows what iCloud sent, where Sent holds the one Ancela wrote.
        // Sent from and to the owner's domain address, it arrived within the run (2026-11-11); sent to
        // the old account's own iCloud address, it never had.
        var (delivered, arrived) = await FindAsync(_client, new EmailSearch { Subject = Subject });
        _output.WriteLine($"Delivered after {arrived.TotalSeconds:0} s: {delivered.Length}");
        delivered.Should().ContainSingle().Which.FromAddress.Should().Be(_from, because: "Ancela sends only from the owner's domain, never the iCloud address");
        // iCloud keeps no copy of its own (tried 2026-11-05), so Ancela's is the only one.
        (await _client.ListEmailsAsync(new EmailSearch { Folder = "Sent", Subject = Subject })).Emails.Should().ContainSingle(because: "one copy, not iCloud's and Ancela's")
            .Which.FromAddress.Should().Be(_from);
    }

    /// <summary>Puts this test's email in the Inbox, unread: text, a CSV and an embedded picture.</summary>
    private async Task<ImapMailClient?> AppendAsync()
    {
        if (_client is null)
        {
            _output.WriteLine("Skipped: iCloud settings not found in user secrets.");
            return null;
        }

        var builder = new BodyBuilder
        {
            TextBody = $"{_token}body is the first word.\nA second line.\nAnd the last line.",
            HtmlBody = $"<p>{_token}body is the first word.</p><p><img src=\"cid:pixel-{_token}\" width=\"40\" height=\"40\"></p><p>And the last line.</p>",
        };
        var picture = builder.LinkedResources.Add($"pixel-{_token}.png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8z8DAwMDAxMDAwMDAAAANHQEDasKb6QAAAABJRU5ErkJggg=="), new ContentType("image", "png"));
        picture.ContentId = $"pixel-{_token}";
        builder.Attachments.Add($"notes-{_token}.csv", "date,amount\n2026-11-05,12.50\n"u8.ToArray(), new ContentType("text", "csv"));
        var message = new MimeMessage { Subject = Subject, Body = builder.ToMessageBody(), Date = DateTimeOffset.UtcNow };
        message.From.Add(new MailboxAddress("Ancela live test", "ancela-test@example.com"));
        message.To.Add(MailboxAddress.Parse(_account!.Value.User));

        using var imap = await SignInAsync();
        await imap.Inbox.OpenAsync(FolderAccess.ReadWrite);
        await imap.Inbox.AppendAsync(new AppendRequest(message, MessageFlags.None));
        await imap.DisconnectAsync(true);
        return _client;
    }

    /// <summary>Searches until the test's email appears: iCloud may index a new email's body after a delay.</summary>
    private async Task<(EmailSummary[] Emails, TimeSpan Waited)> FindAsync(ImapMailClient client, EmailSearch search)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var found = (await client.ListEmailsAsync(search)).Emails.Where(e => e.Subject == Subject).ToArray();
            if (found.Length > 0 || clock.Elapsed > SearchWait)
                return (found, clock.Elapsed);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    private async Task<ImapClient> SignInAsync()
    {
        var imap = new ImapClient();
        await imap.ConnectAsync("imap.mail.me.com", 993, SecureSocketOptions.SslOnConnect);
        var user = _account!.Value.User;
        await imap.AuthenticateAsync(user.Contains('@') ? user[..user.IndexOf('@')] : user, _account.Value.Password);
        return imap;
    }

    /// <summary>Deletes this test's emails for good, and nothing else, from the Inbox, Junk, Archive, Sent and Deleted Messages.</summary>
    public async Task DisposeAsync()
    {
        if (_client is not null)
            await _client.DisposeAsync();
        if (_account is null)
            return;

        using var imap = await SignInAsync();
        var folders = await imap.GetFoldersAsync(imap.PersonalNamespaces[0]);
        foreach (var folder in folders.Where(f => f.Attributes.HasFlag(FolderAttributes.Inbox) || f.FullName is "INBOX" or "Junk" or "Archive"
            || f.Attributes.HasFlag(FolderAttributes.Sent) || f.Attributes.HasFlag(FolderAttributes.Trash)))
        {
            await folder.OpenAsync(FolderAccess.ReadWrite);
            var mine = await folder.SearchAsync(SearchQuery.SubjectContains(_token));
            if (mine.Count == 0)
                continue;
            await folder.StoreAsync(mine, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true });
            await folder.ExpungeAsync(mine);  // UID EXPUNGE: only these
            _output.WriteLine($"removed {mine.Count} test email(s) from {folder.FullName}");
        }
        await imap.DisconnectAsync(true);
    }
}
