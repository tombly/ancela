using System.Net;
using MimeKit;

namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// A reply or a forward of an email, built as a mail app builds one, so it reads as part of the
/// conversation where it lands: a reply goes to the sender (or their Reply-To), with "Re:" and
/// the headers that thread it, and quotes the email; a forward carries the email's text, its
/// pictures and its attachments under "Fwd:". <see cref="ImapMailClient"/> sends what this builds.
/// </summary>
public static class MailComposer
{
    /// <summary>
    /// The reply to <paramref name="original"/>, from <paramref name="from"/>: to its Reply-To, else its
    /// sender; with <paramref name="replyAll"/>, copied to everyone else it went to, except the
    /// owner's own addresses (<paramref name="ownAddresses"/>), which would send the owner a copy.
    /// </summary>
    public static MimeMessage Reply(MimeMessage original, MailboxAddress from, string body, bool replyAll,
        IReadOnlyCollection<string> ownAddresses, TimeZoneInfo timeZone)
    {
        var reply = new MimeMessage();
        reply.From.Add(from);

        var own = new HashSet<string>(ownAddresses.Append(from.Address), StringComparer.OrdinalIgnoreCase);
        var to = (original.ReplyTo.Mailboxes.Any() ? original.ReplyTo : original.From).Mailboxes
            .Where(m => !own.Contains(m.Address)).DistinctBy(m => m.Address, StringComparer.OrdinalIgnoreCase).ToList();
        if (to.Count == 0)
            throw new InvalidOperationException("That email has no sender to reply to, other than the user's own address.");
        reply.To.AddRange(to);

        if (replyAll)
        {
            var already = new HashSet<string>(to.Select(m => m.Address), StringComparer.OrdinalIgnoreCase);
            reply.Cc.AddRange(original.To.Mailboxes.Concat(original.Cc.Mailboxes)
                .Where(m => !own.Contains(m.Address) && already.Add(m.Address)));
        }

        reply.Subject = WithPrefix("Re:", original.Subject);
        if (!string.IsNullOrEmpty(original.MessageId))
        {
            reply.InReplyTo = original.MessageId;
            foreach (var id in original.References)
                reply.References.Add(id);
            reply.References.Add(original.MessageId);
        }

        var sender = original.From.Mailboxes.FirstOrDefault();
        var quoted = string.Join("\n", OriginalText(original).Split('\n').Select(line => line.Length == 0 ? ">" : $"> {line}"));
        reply.Body = new TextPart("plain")
        {
            Text = $"{body.TrimEnd()}\n\nOn {When(original.Date, timeZone)}, {Name(sender)} wrote:\n\n{quoted}\n",
        };
        return reply;
    }

    /// <summary>
    /// <paramref name="original"/> forwarded to <paramref name="to"/>, after the user's
    /// <paramref name="note"/>: its text and HTML as they are, the pictures its HTML shows, and its
    /// attachments.
    /// </summary>
    public static MimeMessage Forward(MimeMessage original, MailboxAddress from, MailboxAddress to, string? note, TimeZoneInfo timeZone)
    {
        var forward = new MimeMessage();
        forward.From.Add(from);
        forward.To.Add(to);
        forward.Subject = WithPrefix("Fwd:", original.Subject);

        var headers = new List<(string Name, string Value)>
        {
            ("From", Name(original.From.Mailboxes.FirstOrDefault())),
            ("Date", When(original.Date, timeZone)),
            ("Subject", original.Subject ?? string.Empty),
            ("To", string.Join(", ", original.To.Mailboxes.Select(Name))),
        };
        if (original.Cc.Mailboxes.Any())
            headers.Add(("Cc", string.Join(", ", original.Cc.Mailboxes.Select(Name))));
        var lead = string.IsNullOrWhiteSpace(note) ? string.Empty : note.Trim();

        var builder = new BodyBuilder
        {
            TextBody = $"{lead}\n\n---------- Forwarded message ----------\n"
                + string.Join("\n", headers.Select(h => $"{h.Name}: {h.Value}")) + $"\n\n{OriginalText(original)}\n",
        };
        if (original.HtmlBody is { } html)
        {
            builder.HtmlBody = $"<p>{Html(lead).Replace("\n", "<br>")}</p><p>---------- Forwarded message ----------<br>"
                + string.Join("<br>", headers.Select(h => $"{h.Name}: {Html(h.Value)}")) + $"</p>{html}";
            // The pictures the HTML shows by Content-ID go along, or the forward shows broken images.
            foreach (var picture in original.BodyParts.OfType<MimePart>().Where(p => p.ContentId is not null && !p.IsAttachment))
                builder.LinkedResources.Add(picture);
        }
        foreach (var (_, entity) in ImapMailClient.Attachments(original))
            builder.Attachments.Add(entity);

        forward.Body = builder.ToMessageBody();
        return forward;
    }

    private static string OriginalText(MimeMessage original) =>
        (original.TextBody ?? ImapMailClient.HtmlText(original.HtmlBody)).Replace("\r\n", "\n").TrimEnd();

    // Re: and Fwd: once: a reply to a reply keeps one.
    private static string WithPrefix(string prefix, string? subject) =>
        string.IsNullOrWhiteSpace(subject) ? prefix.TrimEnd(':')
        : subject.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? subject
        : $"{prefix} {subject}";

    private static string When(DateTimeOffset date, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTime(date, timeZone).ToString("ddd, MMM d, yyyy 'at' h:mm tt", System.Globalization.CultureInfo.InvariantCulture);

    private static string Name(MailboxAddress? mailbox) =>
        mailbox is null ? "an unknown sender"
        : string.IsNullOrWhiteSpace(mailbox.Name) || mailbox.Name == mailbox.Address ? mailbox.Address
        : $"{mailbox.Name} <{mailbox.Address}>";

    private static string Html(string text) => WebUtility.HtmlEncode(text);
}
