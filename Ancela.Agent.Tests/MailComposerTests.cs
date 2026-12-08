using Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;
using FluentAssertions;
using MimeKit;

namespace Ancela.Agent.Tests;

/// <summary>
/// A reply and a forward as a mail app builds them: a reply threads under the email and quotes it,
/// and never copies the owner's own addresses; a forward carries the whole email.
/// </summary>
public class MailComposerTests
{
    private static readonly MailboxAddress Owner = new("Owner", "owner@owner.example");
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static MimeMessage Email(string body = "Can you make Thursday at 3pm?\n\nThanks,\nBob")
    {
        var email = new MimeMessage();
        email.From.Add(new MailboxAddress("Bob", "bob@example.com"));
        email.To.Add(Owner);
        email.To.Add(new MailboxAddress("Sam", "sam@example.com"));
        email.Cc.Add(new MailboxAddress(null, "owner-icloud@icloud.example"));
        email.Cc.Add(new MailboxAddress("Ana", "ana@example.org"));
        email.Subject = "Thursday";
        email.MessageId = "thursday@example.com";
        email.References.Add("earlier@example.com");
        email.Date = new DateTimeOffset(2026, 12, 7, 23, 0, 0, TimeSpan.Zero);
        email.Body = new TextPart("plain") { Text = body };
        return email;
    }

    [Fact]
    public void AReply_GoesToTheSender_ThreadedUnderTheEmail_AndQuotesIt()
    {
        var reply = MailComposer.Reply(Email(), Owner, "Yes, 3 works.", replyAll: false, ["owner-icloud@icloud.example"], Pacific);

        reply.From.Mailboxes.Single().Address.Should().Be("owner@owner.example");
        reply.To.Mailboxes.Select(m => m.Address).Should().Equal("bob@example.com");
        reply.Cc.Count.Should().Be(0);
        reply.Subject.Should().Be("Re: Thursday");
        reply.InReplyTo.Should().Be("thursday@example.com");
        reply.References.Should().Equal("earlier@example.com", "thursday@example.com");
        reply.TextBody.Should().StartWith("Yes, 3 works.\n\nOn Mon, Dec 7, 2026 at 3:00 PM, Bob <bob@example.com> wrote:")
            .And.Contain("> Can you make Thursday at 3pm?\n>\n> Thanks,\n> Bob");
    }

    [Fact]
    public void AReplyToAll_CopiesEveryoneElse_ButNeverTheOwnersOwnAddresses()
    {
        var reply = MailComposer.Reply(Email(), Owner, "Yes.", replyAll: true, ["owner-icloud@icloud.example"], Pacific);

        reply.To.Mailboxes.Select(m => m.Address).Should().Equal("bob@example.com");
        reply.Cc.Mailboxes.Select(m => m.Address).Should().Equal("sam@example.com", "ana@example.org");
    }

    [Fact]
    public void AReply_GoesToReplyTo_WhenTheEmailNamesOne()
    {
        var email = Email();
        email.ReplyTo.Add(new MailboxAddress("Bob's office", "office@example.com"));

        var reply = MailComposer.Reply(email, Owner, "Yes.", replyAll: false, [], Pacific);

        reply.To.Mailboxes.Select(m => m.Address).Should().Equal("office@example.com");
    }

    [Fact]
    public void AReplyToAReply_KeepsOneRe()
    {
        var email = Email();
        email.Subject = "RE: Thursday";

        MailComposer.Reply(email, Owner, "Yes.", replyAll: false, [], Pacific).Subject.Should().Be("RE: Thursday");
    }

    [Fact]
    public void AReply_ToTheOwnersOwnEmail_IsRefused()
    {
        var email = Email();
        email.From.Clear();
        email.From.Add(Owner);

        var act = () => MailComposer.Reply(email, Owner, "Yes.", replyAll: false, [], Pacific);

        act.Should().Throw<InvalidOperationException>().WithMessage("*no sender to reply to*");
    }

    [Fact]
    public void AForward_CarriesTheNote_TheEmailsHeaders_ItsText_AndItsAttachments()
    {
        var email = Email();
        var builder = new BodyBuilder { TextBody = "Agenda attached." };
        builder.Attachments.Add("agenda.txt", "1. Budget\n2. Dates"u8.ToArray());
        email.Body = builder.ToMessageBody();

        var forward = MailComposer.Forward(email, Owner, new MailboxAddress(null, "sam@example.com"), "FYI, see below.", Pacific);

        forward.To.Mailboxes.Select(m => m.Address).Should().Equal("sam@example.com");
        forward.Subject.Should().Be("Fwd: Thursday");
        forward.TextBody.Should().StartWith("FYI, see below.\n\n---------- Forwarded message ----------\nFrom: Bob <bob@example.com>\n"
            + "Date: Mon, Dec 7, 2026 at 3:00 PM\nSubject: Thursday\n")
            .And.Contain("Agenda attached.");
        forward.Attachments.OfType<MimePart>().Select(a => a.FileName).Should().Equal("agenda.txt");
    }

    [Fact]
    public void AForward_OfAnHtmlEmail_KeepsItsHtml_AndThePicturesItShows()
    {
        var email = Email();
        var builder = new BodyBuilder { HtmlBody = "<p>See the <b>map</b>: <img src=\"cid:map@example.com\"></p>" };
        var map = builder.LinkedResources.Add("map.png", new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        map.ContentId = "map@example.com";
        email.Body = builder.ToMessageBody();

        var forward = MailComposer.Forward(email, Owner, new MailboxAddress(null, "sam@example.com"), null, Pacific);

        forward.HtmlBody.Should().Contain("<b>map</b>").And.Contain("cid:map@example.com");
        forward.BodyParts.OfType<MimePart>().Should().Contain(p => p.ContentId == "map@example.com");
        forward.TextBody.Should().StartWith("\n\n---------- Forwarded message ----------").And.Contain("See the map");
    }
}
