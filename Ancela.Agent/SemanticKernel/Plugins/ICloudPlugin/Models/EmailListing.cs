namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// What the mail client found: the folder's counts, how many emails matched, the newest of them, and
/// with a time window, how many match everything else but arrived outside it.
/// </summary>
public record EmailListing(string Folder, int EmailsInFolder, int UnreadInFolder, int Matching, IReadOnlyList<EmailSummary> Emails, int OutsideWindow = 0);

/// <summary>One email in a listing, as the server has it; <see cref="ICloudPlugin"/> puts it on the user's clock and names the sender as their contacts do.</summary>
public record EmailSummary(string Id, string Subject, string? FromName, string FromAddress, DateTimeOffset Received, string Preview, bool IsRead, bool IsFlagged = false);
