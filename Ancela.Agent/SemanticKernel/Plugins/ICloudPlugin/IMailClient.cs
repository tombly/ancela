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
    Task<string> SendEmailAsync(string toAddress, string subject, string body);
    Task<int> GetLinkedImageCountAsync(string messageId);
    Task<EmailEpubModel> RenderEmailAsEpubAsync(string messageId, TimeZoneInfo timeZone, bool includeLinkedImages);
}
