using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Ancela.Agent.Services;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MimeKit.Text;

namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// The owner's iCloud mail over IMAP (imap.mail.me.com) and SMTP (smtp.mail.me.com), signed in with
/// an app-specific password (ICLOUD_USERNAME, the full iCloud Mail address, and ICLOUD_APP_PASSWORD),
/// sending from the owner's own domain (ICLOUD_FROM_ADDRESS, <see cref="SendingAddress(string?)"/>).
/// The same tools and results as Microsoft Graph's, which this replaced on 2026-11-11; read on 2026-11-05 against the
/// real account: iCloud has no MOVE or SPECIAL-USE extension, but marks Sent Messages and Deleted
/// Messages with their LIST attributes and has UIDPLUS. Ids are the folder and the IMAP UID
/// (<see cref="ImapSearch.EmailId"/>).
/// </summary>
public sealed class ImapMailClient(ILinkedImageFetcher _imageFetcher) : IMailClient, IAsyncDisposable
{
    private const string ImapHost = "imap.mail.me.com";
    private const string SmtpHost = "smtp.mail.me.com";

    /// <summary>The most emails returned per listing, as for Graph.</summary>
    private const int EmailResultCap = 50;

    /// <summary>The length of a listing's preview, as Graph's bodyPreview.</summary>
    private const int PreviewLength = 255;

    /// <summary>The most an attachment may weigh to be read, as for Graph.</summary>
    private const long AttachmentSizeCap = 3_000_000;

    private readonly string _user = Environment.GetEnvironmentVariable("ICLOUD_USERNAME") ?? throw new InvalidOperationException("ICLOUD_USERNAME not set");
    private readonly string _password = Environment.GetEnvironmentVariable("ICLOUD_APP_PASSWORD") ?? throw new InvalidOperationException("ICLOUD_APP_PASSWORD not set");

    // Read when sending, not here, so the reads work without it.
    private readonly string? _from = Environment.GetEnvironmentVariable("ICLOUD_FROM_ADDRESS");

    private static readonly HashSet<string> ICloudDomains = new(StringComparer.OrdinalIgnoreCase) { "icloud.com", "me.com", "mac.com" };

    // One connection, used one call at a time: signing in takes most of a second, and a DMARC run
    // makes a dozen calls. Messages are handled one at a time anyway (host.json).
    private readonly ImapClient _imap = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IList<IMailFolder>? _folders;

    // Each folder's UIDVALIDITY when last listed. If iCloud renumbers a folder, an id from before
    // could name another email, so a call with one is refused rather than acting on the wrong email.
    private readonly Dictionary<string, uint> _uidValidity = [];

    public Task<EmailListing> ListEmailsAsync(EmailSearch search) =>
        InFolderAsync(search.Folder, FolderAccess.ReadOnly, listing: true, async (mailbox, key) =>
        {
            var unread = (await mailbox.SearchAsync(SearchQuery.NotSeen)).Count;
            // A search covers the whole folder: it is how the model reaches mail older than the
            // newest EmailResultCap. IMAP's dates are whole days, so a time window is applied here.
            IList<UniqueId> matching = await mailbox.SearchAsync(ImapSearch.Query(search));
            var outsideWindow = 0;
            if (search.Since is not null || search.Before is not null)
            {
                if (matching.Count > 0)
                    matching = [.. (await mailbox.FetchAsync(matching, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate))
                        .Where(s => s.InternalDate is { } at && ImapSearch.InWindow(search, at))
                        .Select(s => s.UniqueId)];
                // What the window left out, so a window can't hide emails unseen: asked for
                // yesterday's DMARC reports, the model took them to have arrived yesterday, and
                // reports about a day arrive the morning after (2026-12-05, in a test).
                outsideWindow = (await mailbox.SearchAsync(ImapSearch.Query(search with { Since = null, Before = null }))).Count - matching.Count;
            }

            var newest = matching.OrderByDescending(u => u.Id).Take(EmailResultCap).ToList();
            var emails = newest.Count == 0 ? [] : (await mailbox.FetchAsync(newest,
                    MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate
                    | MessageSummaryItems.Flags | MessageSummaryItems.PreviewText))
                .OrderByDescending(s => s.InternalDate)
                .Select(s => new EmailSummary(
                    ImapSearch.EmailId(key, s.UniqueId),
                    s.Envelope?.Subject ?? string.Empty,
                    s.Envelope?.From.Mailboxes.FirstOrDefault()?.Name is { Length: > 0 } name ? name : null,
                    s.Envelope?.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
                    s.InternalDate ?? DateTimeOffset.MinValue,
                    Preview(s.PreviewText),
                    s.Flags?.HasFlag(MessageFlags.Seen) ?? false,
                    s.Flags?.HasFlag(MessageFlags.Flagged) ?? false))
                .ToList();
            return new EmailListing(DisplayName(mailbox), mailbox.Count, unread, matching.Count, emails, outsideWindow);
        });

    public Task<MailFolderModel[]> GetFoldersAsync() =>
        ConnectedAsync(async () =>
        {
            _folders = await _imap.GetFoldersAsync(_imap.PersonalNamespaces[0]);
            var folders = new List<MailFolderModel>();
            foreach (var folder in _folders.Prepend(_imap.Inbox).DistinctBy(f => f.FullName)
                .Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent)))
            {
                await folder.StatusAsync(StatusItems.Count | StatusItems.Unread);
                folders.Add(new MailFolderModel { Name = DisplayName(folder), Emails = folder.Count, Unread = folder.Unread });
            }
            return folders.OrderBy(f => f.Name == "Inbox" ? 0 : 1).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        });

    public Task<EmailContentModel> GetEmailAsync(string messageId)
    {
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        return InFolderAsync(folder, FolderAccess.ReadOnly, listing: false, async (mailbox, _) =>
        {
            var summary = await SummaryAsync(mailbox, uid, MessageSummaryItems.InternalDate);
            var message = await mailbox.GetMessageAsync(uid);  // BODY.PEEK: reading doesn't mark it read
            var (body, truncated) = MailText.TidyBody(message.TextBody ?? HtmlText(message.HtmlBody));
            return new EmailContentModel
            {
                Id = messageId,
                Subject = message.Subject ?? string.Empty,
                From = message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
                To = [.. message.To.Mailboxes.Select(m => m.Address)],
                Cc = [.. message.Cc.Mailboxes.Select(m => m.Address)],
                ReceivedDateTime = summary.InternalDate ?? message.Date,
                Body = body,
                Truncated = truncated,
                Attachments = [.. Attachments(message).Select(a => a.Name)],
            };
        });
    }

    public Task<AttachmentContentModel> GetAttachmentAsync(string messageId, string attachmentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentName);
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        return InFolderAsync(folder, FolderAccess.ReadOnly, listing: false, async (mailbox, _) =>
        {
            await SummaryAsync(mailbox, uid, MessageSummaryItems.UniqueId);
            var message = await mailbox.GetMessageAsync(uid);
            var attachments = Attachments(message);
            var (name, entity) = attachments.FirstOrDefault(a => string.Equals(a.Name, attachmentName, StringComparison.OrdinalIgnoreCase));
            if (entity is null)
                throw new NotInEmailException(attachments.Count == 0
                    ? "That email has no attachments."
                    : $"That email has no attachment named '{attachmentName}'. Its attachments: {string.Join(", ", attachments.Select(a => a.Name))}.");
            if (entity is not MimePart part)
                throw new InvalidOperationException($"{name} is an attached email, not a file, so read_attachment can't open it.");

            using var content = new MemoryStream();
            await part.Content.DecodeToAsync(content);
            if (content.Length > AttachmentSizeCap)
                throw new InvalidOperationException($"{name} is {content.Length / 1_000_000.0:0.#} MB, more than the {AttachmentSizeCap / 1_000_000} MB Ancela downloads.");
            return AttachmentText.Read(name, content.ToArray());
        });
    }

    public Task<string> MarkReadAsync(string messageId, bool read)
    {
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        return InFolderAsync(folder, FolderAccess.ReadWrite, listing: false, async (mailbox, _) =>
        {
            var summary = await SummaryAsync(mailbox, uid, MessageSummaryItems.Envelope | MessageSummaryItems.Flags);
            var state = read ? "read" : "unread";
            if ((summary.Flags?.HasFlag(MessageFlags.Seen) ?? false) == read)
                return Changed(summary, $"That email is already marked as {state}");

            await mailbox.StoreAsync(uid, new StoreFlagsRequest(read ? StoreAction.Add : StoreAction.Remove, MessageFlags.Seen) { Silent = true });
            return Changed(summary, $"Marked as {state}");
        });
    }

    public Task<string> MoveToDeletedItemsAsync(string messageId) => MoveAsync(messageId, DeletedKey);

    public Task<string> MoveAsync(string messageId, string folder)
    {
        var (from, uid) = ImapSearch.ParseEmailId(messageId);
        return InFolderAsync(from, FolderAccess.ReadWrite, listing: false, async (mailbox, key) =>
        {
            var summary = await SummaryAsync(mailbox, uid, MessageSummaryItems.Envelope);
            var (target, targetKey) = await FolderAsync(folder);
            if (targetKey == key)
                return Changed(summary, $"That email is already in {DisplayName(target)}");

            // Without MOVE, MailKit copies the email, marks it \Deleted and expunges it. Only UIDPLUS
            // limits that expunge to this one email; without it, it would also remove any other email
            // in the folder marked \Deleted, which here means permanently.
            if (!_imap.Capabilities.HasFlag(ImapCapabilities.Move) && !_imap.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                throw new InvalidOperationException("iCloud's mail server offers neither MOVE nor UIDPLUS, so an email can't be moved safely.");

            var moved = await mailbox.MoveToAsync(uid, target);
            // UIDPLUS gives the email's UID in its new folder, so the model can keep working on it.
            return Changed(summary, $"Moved to {DisplayName(target)}")
                + (moved is { } newUid ? $" Its id is now {ImapSearch.EmailId(targetKey, newUid)}." : " It has a new id there: list that folder to find it.");
        });
    }

    public Task<string> FlagAsync(string messageId, bool flagged)
    {
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        return InFolderAsync(folder, FolderAccess.ReadWrite, listing: false, async (mailbox, _) =>
        {
            var summary = await SummaryAsync(mailbox, uid, MessageSummaryItems.Envelope | MessageSummaryItems.Flags);
            var state = flagged ? "flagged" : "not flagged";
            if ((summary.Flags?.HasFlag(MessageFlags.Flagged) ?? false) == flagged)
                return Changed(summary, $"That email is already {state}");

            await mailbox.StoreAsync(uid, new StoreFlagsRequest(flagged ? StoreAction.Add : StoreAction.Remove, MessageFlags.Flagged) { Silent = true });
            return Changed(summary, flagged ? "Flagged" : "Unflagged");
        });
    }

    public async Task<string> SendEmailAsync(string toAddress, string subject, string body)
    {
        var from = SendingAddress();
        var to = Recipient(toAddress);

        var message = new MimeMessage();
        message.From.Add(from);
        message.To.Add(to);
        message.Subject = subject;
        message.Body = new TextPart(TextFormat.Plain) { Text = body };

        await SendAsync(message);
        return $"Email sent successfully to {to.Address}";
    }

    public async Task<string> ReplyAsync(string messageId, string body, bool replyAll, TimeZoneInfo timeZone)
    {
        var from = SendingAddress();
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        var original = await InFolderAsync(folder, FolderAccess.ReadOnly, listing: false, async (mailbox, _) =>
        {
            await SummaryAsync(mailbox, uid, MessageSummaryItems.UniqueId);
            return await mailbox.GetMessageAsync(uid);
        });

        var reply = MailComposer.Reply(original, from, body, replyAll, [_user], timeZone);
        await SendAsync(reply);
        // As a mail app does, so the user's mail app shows it was answered.
        await InFolderAsync(folder, FolderAccess.ReadWrite, listing: false, async (mailbox, _) =>
        {
            await mailbox.StoreAsync(uid, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Answered) { Silent = true });
            return true;
        });
        return MailText.Changed(original.Subject, original.From.Mailboxes.FirstOrDefault()?.Address,
            $"Replied to {string.Join(", ", reply.To.Mailboxes.Concat(reply.Cc.Mailboxes).Select(m => m.Address))}");
    }

    public async Task<string> ForwardAsync(string messageId, string toAddress, string? note, TimeZoneInfo timeZone)
    {
        var from = SendingAddress();
        var to = Recipient(toAddress);
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        var original = await InFolderAsync(folder, FolderAccess.ReadOnly, listing: false, async (mailbox, _) =>
        {
            await SummaryAsync(mailbox, uid, MessageSummaryItems.UniqueId);
            return await mailbox.GetMessageAsync(uid);
        });

        await SendAsync(MailComposer.Forward(original, from, to, note, timeZone));
        return MailText.Changed(original.Subject, original.From.Mailboxes.FirstOrDefault()?.Address, $"Forwarded to {to.Address}");
    }

    // A name the model passed for an address ("Bob") fails here rather than at iCloud.
    private static MailboxAddress Recipient(string toAddress) =>
        MailboxAddress.TryParse(toAddress, out var to) && to.Address.Contains('@')
            ? to
            : throw new InvalidOperationException($"'{toAddress}' isn't an email address.");

    private async Task SendAsync(MimeMessage message)
    {
        using (var smtp = new SmtpClient())
        {
            await smtp.ConnectAsync(SmtpHost, 587, SecureSocketOptions.StartTls);
            await smtp.AuthenticateAsync(_user, _password);
            await smtp.SendAsync(message);
            await smtp.DisconnectAsync(true);
        }

        // Graph kept a copy in Sent Items (SaveToSentItems); iCloud's SMTP server keeps none (tried
        // 2026-11-05: exactly this one copy), so it goes into Sent Messages here, read, where
        // get_recent_emails' Sent folder finds it.
        await InFolderAsync(SentKey, FolderAccess.ReadWrite, listing: true,
            async (mailbox, _) => await mailbox.AppendAsync(new AppendRequest(message, MessageFlags.Seen)));
    }

    public Task<int> GetLinkedImageCountAsync(string messageId)
    {
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        return InFolderAsync(folder, FolderAccess.ReadOnly, listing: false, async (mailbox, _) =>
        {
            await SummaryAsync(mailbox, uid, MessageSummaryItems.UniqueId);
            var message = await mailbox.GetMessageAsync(uid);
            return EmailImages.ImageSources(message.HtmlBody ?? string.Empty).Count(EmailImages.IsLinked);
        });
    }

    /// <summary>
    /// The email as an EPUB for the reMarkable (<see cref="EmailEpub"/>): embedded pictures always,
    /// linked ones only with <paramref name="includeLinkedImages"/>, the owner's yes, since
    /// downloading them tells the sender the email was opened.
    /// </summary>
    public async Task<EmailEpubModel> RenderEmailAsEpubAsync(string messageId, TimeZoneInfo timeZone, bool includeLinkedImages)
    {
        var (folder, uid) = ImapSearch.ParseEmailId(messageId);
        var message = await InFolderAsync(folder, FolderAccess.ReadOnly, listing: false, async (mailbox, _) =>
        {
            await SummaryAsync(mailbox, uid, MessageSummaryItems.UniqueId);
            return await mailbox.GetMessageAsync(uid);
        });

        var email = new EmailEpub.EmailPage(
            Addresses(message.From), message.Date == DateTimeOffset.MinValue ? null : message.Date, Addresses(message.To),
            message.Cc.Count > 0 ? Addresses(message.Cc) : null, message.Subject,
            message.HtmlBody ?? message.TextBody ?? string.Empty, BodyIsHtml: message.HtmlBody is not null);
        var sources = email.BodyIsHtml ? EmailImages.ImageSources(email.Body) : [];

        var images = new Dictionary<string, MediaItem>();
        foreach (var part in message.BodyParts.OfType<MimePart>().Where(p => p.ContentId is not null && p.ContentType.MediaType == "image"))
        {
            using var bytes = new MemoryStream();
            await part.Content.DecodeToAsync(bytes);
            if (bytes.Length <= EmailEpub.ImageLimitBytes)
                images[EmailImages.EmbeddedSource(part.ContentId)] = new MediaItem(bytes.ToArray(), part.ContentType.MimeType.ToLowerInvariant());
        }
        if (includeLinkedImages)
        {
            foreach (var (url, image) in await _imageFetcher.FetchAsync(sources.Where(EmailImages.IsLinked)))
                images[url] = image;
        }

        var book = EmailEpub.Build(email, [.. Attachments(message).Select(a => a.Name)], images, includeLinkedImages, timeZone);
        return new EmailEpubModel
        {
            Subject = message.Subject,
            Epub = book.Epub,
            LinkedImages = sources.Count(EmailImages.IsLinked),
            ImagesMissing = book.ImagesMissing,
        };
    }

    /// <summary>Signs in and selects the Inbox: what check_services reports as "icloud-mail".</summary>
    public Task<int> CheckAsync() =>
        InFolderAsync(InboxKey, FolderAccess.ReadOnly, listing: true, (mailbox, _) => Task.FromResult(mailbox.Count));

    /// <summary>The address this client sends from, or why it sends nothing (<see cref="SendingAddress(string?)"/>).</summary>
    public MailboxAddress SendingAddress() => SendingAddress(_from);

    /// <summary>
    /// The address to send from: ICLOUD_FROM_ADDRESS, the owner's own domain. The owner sends only
    /// from that address, never from the iCloud address Ancela signs in with (2026-11-11), so with
    /// none set, or an iCloud one (icloud.com, me.com, mac.com), sending is refused rather than
    /// falling back to the sign-in address.
    /// </summary>
    public static MailboxAddress SendingAddress(string? from)
    {
        if (!MailboxAddress.TryParse(from ?? string.Empty, out var address) || !address.Address.Contains('@'))
            throw new InvalidOperationException("There's no address to send from (ICLOUD_FROM_ADDRESS holds no email address), so sending is off.");
        if (ICloudDomains.Contains(address.Domain))
            throw new InvalidOperationException("The address to send from (ICLOUD_FROM_ADDRESS) is an iCloud address, which Ancela never sends from, so sending is off.");
        return address;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a folder, named or keyed as <see cref="FolderAsync"/> takes it,
    /// handing it the folder's key for ids.
    /// </summary>
    private Task<T> InFolderAsync<T>(string folder, FolderAccess access, bool listing, Func<IMailFolder, string, Task<T>> work) =>
        ConnectedAsync(async () =>
        {
            var (mailbox, key) = await FolderAsync(folder);
            await mailbox.OpenAsync(access);
            CheckIdsStillHold(key, mailbox.UidValidity, listing);
            return await work(mailbox, key);
        });

    /// <summary>
    /// Runs <paramref name="work"/> signed in, one call at a time. iCloud closes an idle connection,
    /// so a call that finds it gone signs in again and runs once more; a call that changes something
    /// either ran or didn't.
    /// </summary>
    private async Task<T> ConnectedAsync<T>(Func<Task<T>> work)
    {
        await _lock.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await SignInAsync();
                    return await work();
                }
                catch (Exception ex) when (attempt == 1 && ex is ServiceNotConnectedException or IOException or SocketException or ImapProtocolException)
                {
                    try { await _imap.DisconnectAsync(false); } catch (Exception) { }
                    _folders = null;
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SignInAsync()
    {
        if (_imap.IsConnected && _imap.IsAuthenticated)
            return;

        if (!_imap.IsConnected)
            await _imap.ConnectAsync(ImapHost, 993, SecureSocketOptions.SslOnConnect);
        // Apple: IMAP takes the name part of the iCloud Mail address, or failing that the full one.
        var at = _user.IndexOf('@');
        try
        {
            await _imap.AuthenticateAsync(at > 0 ? _user[..at] : _user, _password);
        }
        catch (AuthenticationException) when (at > 0)
        {
            await _imap.AuthenticateAsync(_user, _password);
        }
    }

    private const string InboxKey = "inbox";
    private const string SentKey = "sent";
    private const string DeletedKey = "deleted";

    /// <summary>
    /// A folder by its name or its key in ids. Sent Messages and Deleted Messages are found by their
    /// LIST attributes, which iCloud sets without SPECIAL-USE, else by Apple's names for them, and
    /// keyed sent and deleted; "Sent", "Deleted" and "Trash" name them too.
    /// </summary>
    private async Task<(IMailFolder Folder, string Key)> FolderAsync(string folder)
    {
        var key = ImapSearch.FolderKey(folder) switch
        {
            "sent-messages" => SentKey,
            "deleted-messages" or "trash" => DeletedKey,
            var other => other,
        };
        if (key == InboxKey)
            return (_imap.Inbox, InboxKey);

        for (var refreshed = false; ; refreshed = true)
        {
            _folders ??= await _imap.GetFoldersAsync(_imap.PersonalNamespaces[0]);
            var found = _folders.FirstOrDefault(f => KeyOf(f) == key && !f.Attributes.HasFlag(FolderAttributes.NoSelect));
            if (found is not null)
                return (found, key);
            if (refreshed)
                throw new InvalidOperationException($"There's no mail folder named '{folder}'. The folders are: "
                    + string.Join(", ", _folders.Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect)).Select(DisplayName).Prepend("Inbox").Distinct()) + ".");
            _folders = null;  // made since it was listed, perhaps
        }
    }

    private static string KeyOf(IMailFolder folder) =>
        folder.Attributes.HasFlag(FolderAttributes.Inbox) || folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? InboxKey
        : folder.Attributes.HasFlag(FolderAttributes.Sent) || folder.FullName == "Sent Messages" ? SentKey
        : folder.Attributes.HasFlag(FolderAttributes.Trash) || folder.FullName == "Deleted Messages" ? DeletedKey
        : ImapSearch.FolderKey(folder.FullName);

    private static string DisplayName(IMailFolder folder) => KeyOf(folder) == InboxKey ? "Inbox" : folder.FullName;

    private void CheckIdsStillHold(string key, uint uidValidity, bool listing)
    {
        if (!listing && _uidValidity.TryGetValue(key, out var seen) && seen != uidValidity)
        {
            _uidValidity[key] = uidValidity;
            throw new InvalidOperationException(
                "iCloud renumbered that folder since it was listed, so that id may name another email now. List the emails again.");
        }
        _uidValidity[key] = uidValidity;
    }

    /// <summary>The email's summary, or an error that says it isn't there, rather than an empty result.</summary>
    private static async Task<IMessageSummary> SummaryAsync(IMailFolder mailbox, UniqueId uid, MessageSummaryItems items) =>
        (await mailbox.FetchAsync([uid], items | MessageSummaryItems.UniqueId)).FirstOrDefault()
        ?? throw new InvalidOperationException($"There's no email with that id in {mailbox.FullName}: it may have been moved or deleted. List the emails again.");

    private static string Changed(IMessageSummary summary, string what) =>
        MailText.Changed(summary.Envelope?.Subject, summary.Envelope?.From.Mailboxes.FirstOrDefault()?.Address, what);

    /// <summary>
    /// The email's attachments, as Graph lists them: every file part but the pictures its body shows
    /// (an image with a Content-ID), and attached emails. A report sent as a file, such as a DMARC
    /// report, isn't always marked as an attachment, so a part with a file name counts too.
    /// </summary>
    public static List<(string Name, MimeEntity Entity)> Attachments(MimeMessage message) =>
        [.. message.BodyParts
            .Where(p => p is MessagePart || (p is MimePart part && (part.IsAttachment || part.FileName is not null)
                && !(part.ContentType.MediaType == "image" && part.ContentId is not null && !part.IsAttachment)))
            .Select(p => (p is MimePart part ? part.FileName ?? "(unnamed)" : "(attached email)", p))];

    private static string Addresses(InternetAddressList list) =>
        string.Join("; ", list.Mailboxes.Select(m => string.IsNullOrEmpty(m.Name) || m.Name == m.Address ? m.Address : $"{m.Name} <{m.Address}>"));

    private static string Preview(string? text)
    {
        var preview = Whitespace.Replace(text ?? string.Empty, " ").Trim();
        return preview.Length <= PreviewLength ? preview : preview[..PreviewLength];
    }

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// An HTML body as plain text, for an email with no text part: Graph converted these itself.
    /// Scripts, styles and the head are dropped, block elements become line breaks, and runs of
    /// whitespace in the source become one space, as a browser shows them.
    /// </summary>
    public static string HtmlText(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return string.Empty;

        var text = new StringBuilder();
        var hidden = 0;
        var tokenizer = new HtmlTokenizer(new StringReader(html)) { DecodeCharacterReferences = true };
        while (tokenizer.ReadNextToken(out var token))
        {
            switch (token)
            {
                case HtmlTagToken tag when tag.Id is HtmlTagId.Script or HtmlTagId.Style or HtmlTagId.Head or HtmlTagId.Title:
                    if (tag.IsEndTag)
                        hidden = Math.Max(0, hidden - 1);
                    else if (!tag.IsEmptyElement)
                        hidden++;
                    break;
                case HtmlTagToken tag when tag.Id is HtmlTagId.Br or HtmlTagId.P or HtmlTagId.Div or HtmlTagId.TR or HtmlTagId.LI
                    or HtmlTagId.H1 or HtmlTagId.H2 or HtmlTagId.H3 or HtmlTagId.H4 or HtmlTagId.H5 or HtmlTagId.H6
                    or HtmlTagId.Table or HtmlTagId.BlockQuote or HtmlTagId.HR:
                    text.Append('\n');
                    break;
                case HtmlTagToken { Id: HtmlTagId.TD or HtmlTagId.TH, IsEndTag: true }:
                    text.Append(' ');
                    break;
                case HtmlDataToken data when hidden == 0:
                    text.Append(Whitespace.Replace(data.Data, " "));
                    break;
            }
        }
        return Regex.Replace(text.ToString(), @" *\n *", "\n");
    }

    public async ValueTask DisposeAsync()
    {
        if (_imap.IsConnected)
            await _imap.DisconnectAsync(true);
        _imap.Dispose();
        _lock.Dispose();
    }
}
