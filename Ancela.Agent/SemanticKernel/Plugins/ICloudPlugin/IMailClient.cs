namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// The owner's mail, as the email tools use it: iCloud over IMAP and SMTP (<see cref="ImapMailClient"/>).
/// It reads any of the owner's folders, gives each email an id the other calls take back, and names
/// the email it changed in the result, since the audit log records results and a move changes an
/// email's id.
/// </summary>
public interface IMailClient
{
    Task<EmailListing> ListEmailsAsync(EmailSearch search);
    Task<MailFolderModel[]> GetFoldersAsync();
    Task<EmailContentModel> GetEmailAsync(string messageId);
    Task<AttachmentContentModel> GetAttachmentAsync(string messageId, string attachmentName);
    Task<string> MarkReadAsync(string messageId, bool read);
    Task<string> MoveToDeletedItemsAsync(string messageId);
    /// <summary>Moves the email to another folder, named or keyed as get_recent_emails takes it; the result gives its new id.</summary>
    Task<string> MoveAsync(string messageId, string folder);
    Task<string> FlagAsync(string messageId, bool flagged);
    Task<string> SendEmailAsync(string toAddress, string subject, string body);
    /// <summary>Replies to the email in its thread (<see cref="MailComposer.Reply"/>) and marks it answered.</summary>
    Task<string> ReplyAsync(string messageId, string body, bool replyAll, TimeZoneInfo timeZone);
    /// <summary>Forwards the email, its pictures and attachments, after the user's note (<see cref="MailComposer.Forward"/>).</summary>
    Task<string> ForwardAsync(string messageId, string toAddress, string? note, TimeZoneInfo timeZone);
    Task<int> GetLinkedImageCountAsync(string messageId);
    Task<EmailEpubModel> RenderEmailAsEpubAsync(string messageId, TimeZoneInfo timeZone, bool includeLinkedImages);
}
