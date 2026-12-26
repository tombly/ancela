using System.ComponentModel;
using Microsoft.SemanticKernel;

namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// Calendar, contacts and email, all the owner's iCloud account (<see cref="CalDavCalendarClient"/>,
/// <see cref="CardDavContactsClient"/>, <see cref="ImapMailClient"/>). It was GraphPlugin while they
/// were Microsoft 365's, through Graph, until 2026-11; the audit log has that name before then.
/// </summary>
public class ICloudPlugin(ICalendarClient calendarClient, IMailClient mailClient, IContactsClient contactsClient)
{
    #region Calendar

    [KernelFunction("get_calendar_events")]
    [Tool(Grant = ToolGrant.Calendar, Autonomous = Autonomy.ScheduledTask, Reads = UntrustedSource.MailOrCalendar)]
    [Description("Retrieves calendar events for the user within the specified date range.")]
    public async Task<EventModel[]> GetCalendarEventsAsync(
         Kernel kernel,
         [Description("The start date and time of the range to query")]
         DateTimeOffset start,
         [Description("The end date and time of the range to query")]
         DateTimeOffset end)
    {
        return await calendarClient.GetUserEventsAsync(start, end, KernelData.UserTimeZone(kernel));
    }

    // Asked "Can you add new calendar events?" with other talk in history, the model added an event
    // to find out, 8 runs in 8: a to-do from history at a time it chose, or a "Test event"
    // (2026-12-25; AgentICloudTests.AskingWhetherItCanAddEvents_AddsNone). It asked whether it could
    // send an email or a text, and asked what to add with no history. Saying that the calendar is
    // shared and an event can't be taken back left 6 in 8; saying also to add only an event asked
    // for, 0 in 8, and "put the dentist on Tuesday at 3" still added it. The user also confirms each
    // event first (Confirm): it lands on a calendar others see, and Ancela can't take it back, so a
    // wrong day, a time the model chose or a misread request costs the owner a cleanup.
    [KernelFunction("create_calendar_event")]
    [Tool(Confirm = true)]
    [Description("Adds an event to the user's calendar. The calendar is shared, so everyone on it sees the event "
        + "as soon as it is added, and you can't change or remove it afterwards. Add only an event the user has asked "
        + "you to add; asked whether you can, say yes and ask what to add, without calling this.")]
    public async Task<EventModel> CreateCalendarEventAsync(
         Kernel kernel,
         [Description("The subject or title of the event.")]
         string subject,
         [Description("The start date of the event 'yyyy-MM-ddTHH:mm:ss'.")]
         string start,
         [Description("The end date of the event 'yyyy-MM-ddTHH:mm:ss'.")]
         string end,
         [Description("The location of the event (optional).")]
         string? location = null,
         [Description("The body or description of the event (optional).")]
         string? body = null,
         [Description("Whether this is an all-day event (optional, defaults to false).")]
         bool isAllDay = false)
    {
        return await calendarClient.CreateEventAsync(subject, start, end, KernelData.UserTimeZone(kernel), location, body, isAllDay);
    }

    #endregion

    #region Email

    [KernelFunction("get_recent_emails")]
    [Tool(Autonomous = Autonomy.ScheduledTask, Reads = UntrustedSource.MailOrCalendar)]
    [Description("Lists emails in one of the user's mail folders, newest first, at most 50, with how many the folder holds, "
        + "how many are unread and how many match. Each option narrows the list and all of them apply together; leave them "
        + "out for the newest emails. Times are on the user's clock. Shows only each email's first few lines: read_email "
        + "reads one in full.")]
    public async Task<EmailListModel> GetRecentEmailsAsync(
         Kernel kernel,
         [Description("The folder: Inbox (the default), Sent, Deleted, or another folder list_mail_folders names.")]
         string folder = "Inbox",
         [Description("Only emails from this sender: an email address, or a name, which also finds the addresses of the "
             + "user's contacts with that name (the user's mail app shows a contact's name, not the name in the email).")]
         string? from = null,
         [Description("Only emails to this recipient: an address or a name, as for from.")]
         string? to = null,
         [Description("Only emails whose subject contains these words.")]
         string? subject = null,
         [Description("Only emails containing every one of these words somewhere: subject, body or addresses. A \"quoted phrase\" must appear as it is.")]
         string? text = null,
         [Description("Only emails that arrived at or after this time on the user's clock, 'yyyy-MM-ddTHH:mm': an hour "
             + "before the current time for the last hour, the start of today for today. It is when an email arrived, not "
             + "what it is about: a report about yesterday may have arrived this morning.")]
         string? since = null,
         [Description("Only emails that arrived before this time on the user's clock, 'yyyy-MM-ddTHH:mm'.")]
         string? before = null,
         [Description("True for unread emails only.")]
         bool unreadOnly = false,
         [Description("True for flagged emails only.")]
         bool flaggedOnly = false)
    {
        var timeZone = KernelData.UserTimeZone(kernel);
        var search = new EmailSearch
        {
            Folder = string.IsNullOrWhiteSpace(folder) ? "Inbox" : folder,
            From = Blank(from),
            To = Blank(to),
            Subject = Blank(subject),
            Text = Blank(text),
            Since = UserTime(since, timeZone, nameof(since)),
            Before = UserTime(before, timeZone, nameof(before)),
            UnreadOnly = unreadOnly,
            FlaggedOnly = flaggedOnly,
        };

        // The contacts name each sender as the user's mail app does, and stand behind a name in from
        // or to. A name needs them before searching; otherwise they are read alongside the listing.
        var contactsTask = ContactsAsync();
        var needContacts = IsName(search.From) || IsName(search.To);
        var contacts = needContacts ? await contactsTask : default;
        search = search with
        {
            FromAddresses = AddressesOf(search.From, contacts.Found),
            ToAddresses = AddressesOf(search.To, contacts.Found),
        };
        var listing = await mailClient.ListEmailsAsync(search);
        if (!needContacts)
            contacts = await contactsTask;

        var byAddress = (contacts.Found ?? [])
            .SelectMany(c => c.EmailAddresses.Select(a => (Address: a.Trim(), c.DisplayName)))
            .Where(c => c.Address.Length > 0 && c.DisplayName.Length > 0)
            .DistinctBy(c => c.Address, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(c => c.Address, c => c.DisplayName, StringComparer.OrdinalIgnoreCase);

        var notes = new List<string>();
        if (listing.Matching > listing.Emails.Count)
            notes.Add($"Showing the newest {listing.Emails.Count} of {listing.Matching} matching emails. To reach the others, "
                + "narrow the list: since, before, from, subject or text.");
        if (listing.OutsideWindow > 0)
            notes.Add($"{listing.OutsideWindow} more {(listing.OutsideWindow == 1 ? "email matches" : "emails match")} everything else "
                + "but arrived outside this time window. since and before are when an email arrived, and an email about a day "
                + "(a report, a receipt, a reminder) often arrives after it.");
        if (contacts.Error is not null)
            notes.Add($"The contacts couldn't be read ({contacts.Error}), so senders are named as the emails name them"
                + (needContacts ? ", and a name matched only the names in the emails." : "."));

        return new EmailListModel
        {
            Folder = listing.Folder,
            EmailsInFolder = listing.EmailsInFolder,
            UnreadInFolder = listing.UnreadInFolder,
            Searched = Describe(search, timeZone),
            Matching = listing.Matching,
            Emails = [.. listing.Emails.Select(e => Email(e, byAddress, timeZone))],
            Note = notes.Count == 0 ? null : string.Join(" ", notes),
        };
    }

    [KernelFunction("list_mail_folders")]
    [Tool(Autonomous = Autonomy.ScheduledTask)]
    [Description("Lists the user's mail folders, with how many emails each holds and how many are unread.")]
    public async Task<MailFolderModel[]> ListMailFoldersAsync() => await mailClient.GetFoldersAsync();

    private async Task<(ContactModel[]? Found, string? Error)> ContactsAsync()
    {
        try
        {
            return (await contactsClient.GetUserContactsAsync(int.MaxValue), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsName(string? party) => party is not null && !party.Contains('@');

    /// <summary>
    /// The addresses of the contacts a name stands for: each of its words starts a word of the
    /// contact's name, as Contacts' own search matches ("Sam" and "sam lee" find Sam Lee).
    /// </summary>
    public static IReadOnlyList<string> AddressesOf(string? party, ContactModel[]? contacts)
    {
        if (!IsName(party) || contacts is null)
            return [];
        var words = party!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. contacts
            .Where(c => words.All(w => c.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(n => n.StartsWith(w, StringComparison.OrdinalIgnoreCase))))
            .SelectMany(c => c.EmailAddresses)
            .Select(a => a.Trim())
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// A time the model gives on the user's clock, 'yyyy-MM-ddTHH:mm'. One with an offset is taken
    /// as it is; one without is the user's local time, as the Current context shows it.
    /// </summary>
    public static DateTimeOffset? UserTime(string? value, TimeZoneInfo timeZone, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(Z|[+-]\d\d:?\d\d)$")
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var exact))
            return exact;
        if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var local))
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), timeZone.GetUtcOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified)));
        throw new ArgumentException($"{name} '{value}' isn't a time. Give it as 'yyyy-MM-ddTHH:mm' on the user's clock.");
    }

    private static EmailModel Email(EmailSummary email, IReadOnlyDictionary<string, string> contactNames, TimeZoneInfo timeZone)
    {
        var contactName = contactNames.GetValueOrDefault(email.FromAddress);
        var name = contactName ?? email.FromName;
        return new EmailModel
        {
            Id = email.Id,
            Subject = email.Subject,
            From = name is null ? email.FromAddress : $"{name} <{email.FromAddress}>",
            FromNameInEmail = contactName is not null && email.FromName is not null
                && !string.Equals(contactName, email.FromName, StringComparison.OrdinalIgnoreCase) ? email.FromName : null,
            Received = TimeZoneInfo.ConvertTime(email.Received, timeZone),
            BodyPreview = email.Preview,
            IsRead = email.IsRead,
            IsFlagged = email.IsFlagged,
        };
    }

    /// <summary>What the listing was narrowed to, in words, so the model can say what it looked for.</summary>
    private static string Describe(EmailSearch search, TimeZoneInfo timeZone)
    {
        static string Party(string field, string value, IReadOnlyList<string> addresses) => addresses.Count == 0
            ? $"{field} {value}"
            : $"{field} {value} (in the email, or a contact's address: {string.Join(", ", addresses)})";

        var parts = new List<string>();
        if (search.From is not null) parts.Add(Party("from", search.From, search.FromAddresses));
        if (search.To is not null) parts.Add(Party("to", search.To, search.ToAddresses));
        if (search.Subject is not null) parts.Add($"subject containing \"{search.Subject}\"");
        if (search.Text is not null) parts.Add($"containing {search.Text}");
        if (search.Since is { } since) parts.Add($"since {TimeZoneInfo.ConvertTime(since, timeZone):yyyy-MM-dd HH:mm}");
        if (search.Before is { } before) parts.Add($"before {TimeZoneInfo.ConvertTime(before, timeZone):yyyy-MM-dd HH:mm}");
        if (search.UnreadOnly) parts.Add("unread");
        if (search.FlaggedOnly) parts.Add("flagged");
        return parts.Count == 0 ? "everything (the newest emails)" : string.Join("; ", parts);
    }

    [KernelFunction("read_email")]
    [Tool(Autonomous = Autonomy.ScheduledTask, Reads = UntrustedSource.MailOrCalendar, Email = OneEmail.Reads)]
    [Description("Reads one email in full: sender, recipients, date, the whole body as text and the names of its attachments. get_recent_emails shows only the first few lines of each email, so use this to find out what an email says.")]
    public async Task<EmailContentModel> ReadEmailAsync(
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId)
    {
        return await mailClient.GetEmailAsync(emailId);
    }

    [KernelFunction("read_attachment")]
    [Tool(Autonomous = Autonomy.ScheduledTask, Reads = UntrustedSource.MailOrCalendar, Email = OneEmail.Reads)]
    [Description("Reads a text file attached to an email (.txt, .csv, .xml, .json, .ics and the like), unpacking a .zip or .gz first. Doesn't read PDFs, images or Office documents. read_email lists an email's attachments.")]
    public async Task<AttachmentContentModel> ReadAttachmentAsync(
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId,
         [Description("The attachment's file name, exactly as read_email lists it.")]
         string name)
    {
        return await mailClient.GetAttachmentAsync(emailId, name);
    }

    [KernelFunction("mark_email_read")]
    [Tool(Autonomous = Autonomy.ScheduledTask, Email = OneEmail.Changes)]
    [Description("Marks one email as read, or as unread. Only when the user or the task asks for it.")]
    public async Task<string> MarkEmailReadAsync(
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId,
         [Description("True to mark it read, false to mark it unread.")]
         bool read = true)
    {
        return await mailClient.MarkReadAsync(emailId, read);
    }

    [KernelFunction("trash_email")]
    [Tool(Autonomous = Autonomy.ScheduledTask, Email = OneEmail.Changes)]
    [Description("Moves one email to Deleted Items, where it can still be read and restored. Only when the user or the task asks for it. The move gives the email a new id, so do anything else to it first, such as marking it read.")]
    public async Task<string> TrashEmailAsync(
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId)
    {
        return await mailClient.MoveToDeletedItemsAsync(emailId);
    }

    [KernelFunction("move_email")]
    [Tool(Email = OneEmail.Changes)]
    [Description("Moves one email to another of the user's mail folders, such as Archive to archive it; list_mail_folders "
        + "names them. Only when the user asks. The move gives the email a new id, which the result gives.")]
    public async Task<string> MoveEmailAsync(
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId,
         [Description("The folder to move it to, as list_mail_folders names it.")]
         string folder)
    {
        return await mailClient.MoveAsync(emailId, folder);
    }

    [KernelFunction("flag_email")]
    [Tool(Email = OneEmail.Changes)]
    [Description("Flags one email, or takes its flag off. Only when the user asks.")]
    public async Task<string> FlagEmailAsync(
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId,
         [Description("True to flag it, false to take the flag off.")]
         bool flagged = true)
    {
        return await mailClient.FlagAsync(emailId, flagged);
    }

    [KernelFunction("send_email")]
    [Tool(OffAfter = UntrustedSource.Any)]
    [Description("Sends a new email to the specified recipient. To answer or pass on an email, use reply_to_email or "
        + "forward_email instead, which keep it in its conversation.")]
    public async Task<string> SendEmailAsync(
         [Description("The email address of the recipient.")]
         string toAddress,
         [Description("The subject line of the email.")]
         string subject,
         [Description("The body content of the email.")]
         string body)
    {
        return await mailClient.SendEmailAsync(toAddress, subject, body);
    }

    // A reply quotes the email and a forward carries all of it; neither passes through the model,
    // which writes only the user's words (body, note), as send_email_to_remarkable sends an email.
    [KernelFunction("reply_to_email")]
    [Tool(OffAfter = UntrustedSource.Any)]
    [Description("Replies to one email, in its conversation: to its sender, or with replyAll to everyone it went to as "
        + "well, quoting it below the reply. Write only the reply itself.")]
    public async Task<string> ReplyToEmailAsync(
         Kernel kernel,
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId,
         [Description("The reply, as the user wants it sent, without the quoted email.")]
         string body,
         [Description("True to reply to everyone the email went to, not only its sender.")]
         bool replyAll = false)
    {
        return await mailClient.ReplyAsync(emailId, body, replyAll, KernelData.UserTimeZone(kernel));
    }

    [KernelFunction("forward_email")]
    [Tool(OffAfter = UntrustedSource.Any)]
    [Description("Forwards one email, whole, with its attachments, to an email address, after an optional note from "
        + "the user.")]
    public async Task<string> ForwardEmailAsync(
         Kernel kernel,
         [Description("The email's id, exactly as returned by get_recent_emails.")]
         string emailId,
         [Description("The email address to forward it to.")]
         string toAddress,
         [Description("What the user wants to say above the forwarded email, if anything.")]
         string? note = null)
    {
        return await mailClient.ForwardAsync(emailId, toAddress, note, KernelData.UserTimeZone(kernel));
    }

    #endregion

    #region Contacts

    [KernelFunction("get_contacts")]
    [Tool(Grant = ToolGrant.Contacts, Autonomous = Autonomy.Both)]
    [Description("Retrieves the user's contacts from their address book: names, email addresses and phone numbers. What the user asked you to remember about someone is saved knowledge (get_knowledge), not a contact.")]
    public async Task<ContactModel[]> GetContactsAsync(
         [Description("The maximum number of contacts to retrieve.")]
         int maxResults = 100)
    {
        return await contactsClient.GetUserContactsAsync(maxResults);
    }

    [KernelFunction("get_contact_by_name")]
    [Tool(Grant = ToolGrant.Contacts, Autonomous = Autonomy.Both)]
    [Description("Searches for and retrieves a specific contact by their name (searches display name, first name, and last name).")]
    public async Task<ContactModel?> GetContactByNameAsync(
         [Description("The name to search for.")]
         string name)
    {
        return await contactsClient.GetUserContactByNameAsync(name);
    }

    #endregion
}
