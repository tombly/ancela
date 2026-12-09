namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// Which emails get_recent_emails lists: a folder, and what narrows it. Each part is its own field,
/// not one search string: given a string, the model searched for the words "newest emails" when
/// asked for the last hour's mail (2026-12-05), and found none. <see cref="FromAddresses"/> and
/// <see cref="ToAddresses"/> are the addresses of contacts the name matched, which
/// <see cref="ICloudPlugin"/> looks up: the user's mail app shows a contact's name, not the name in
/// the email.
/// </summary>
public record EmailSearch
{
    /// <summary>A folder's name as list_mail_folders gives it (or Inbox, Sent, Deleted).</summary>
    public string Folder { get; init; } = "Inbox";
    public string? From { get; init; }
    public IReadOnlyList<string> FromAddresses { get; init; } = [];
    public string? To { get; init; }
    public IReadOnlyList<string> ToAddresses { get; init; } = [];
    public string? Subject { get; init; }
    public string? Text { get; init; }
    public DateTimeOffset? Since { get; init; }
    public DateTimeOffset? Before { get; init; }
    public bool UnreadOnly { get; init; }
    public bool FlaggedOnly { get; init; }

    public bool Narrows => From is not null || To is not null || Subject is not null || Text is not null
        || Since is not null || Before is not null || UnreadOnly || FlaggedOnly;
}
