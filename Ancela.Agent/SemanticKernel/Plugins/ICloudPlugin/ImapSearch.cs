using System.Text.RegularExpressions;
using MailKit;
using MailKit.Search;

namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>
/// iCloud email ids, and get_recent_emails' search as IMAP SEARCH. An id is a key for the folder
/// and the email's IMAP UID, "inbox-4821" or "old-receipts-12": a few characters where Graph's were
/// 152, which the model copied wrong one DMARC run in four (2026-11-04).
/// </summary>
public static partial class ImapSearch
{
    public static string EmailId(string folderKey, UniqueId uid) => $"{folderKey}-{uid.Id}";

    /// <summary>
    /// A folder's key in ids: inbox, sent and deleted for the three iCloud marks, else its name in
    /// lower case with anything but letters and digits made a dash ("Old Receipts" is old-receipts).
    /// </summary>
    public static string FolderKey(string fullName) => NotKeyChars().Replace(fullName.ToLowerInvariant(), "-").Trim('-');

    /// <summary>The folder key and UID an id names, or an error the model can act on.</summary>
    public static (string FolderKey, UniqueId Uid) ParseEmailId(string emailId)
    {
        var id = emailId.Trim();
        var dash = id.LastIndexOf('-');
        if (dash > 0 && uint.TryParse(id[(dash + 1)..], out var uid) && uid > 0 && FolderKey(id[..dash]) == id[..dash])
            return (id[..dash], new UniqueId(uid));

        throw new InvalidOperationException(
            $"'{emailId}' isn't an email id from get_recent_emails, which look like inbox-4821. List the emails again and use one of those.");
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotKeyChars();

    // A word or a "quoted phrase".
    [GeneratedRegex(@"""(?<text>[^""]*)""|(?<text>\S+)")]
    private static partial Regex Word();

    /// <summary>
    /// The search as IMAP SEARCH, every part required. A sender or recipient matches the name or
    /// address in the email, or any of the contact addresses the name stands for. Each word of
    /// <see cref="EmailSearch.Text"/> must appear somewhere in the email (TEXT: headers and body), a
    /// "quoted phrase" as it is. IMAP compares only the day of a time, so a time window here is a day
    /// wider on each side, and <see cref="InWindow"/> applies it exactly. Every term is literal text
    /// to IMAP, so the search can only find emails, not change any.
    /// </summary>
    public static SearchQuery Query(EmailSearch search)
    {
        var terms = new List<SearchQuery>();
        if (Party(search.From, search.FromAddresses, SearchQuery.FromContains) is { } from)
            terms.Add(from);
        if (Party(search.To, search.ToAddresses, SearchQuery.ToContains) is { } to)
            terms.Add(to);
        if (!string.IsNullOrWhiteSpace(search.Subject))
            terms.Add(SearchQuery.SubjectContains(search.Subject.Trim()));
        if (!string.IsNullOrWhiteSpace(search.Text))
            terms.AddRange(Word().Matches(search.Text).Select(m => m.Groups["text"].Value)
                .Where(w => w.Length > 0).Select(SearchQuery.MessageContains));
        if (search.Since is { } since)
            terms.Add(SearchQuery.DeliveredAfter(since.UtcDateTime.Date.AddDays(-1)));
        if (search.Before is { } before)
            terms.Add(SearchQuery.DeliveredBefore(before.UtcDateTime.Date.AddDays(2)));
        if (search.UnreadOnly)
            terms.Add(SearchQuery.NotSeen);
        if (search.FlaggedOnly)
            terms.Add(SearchQuery.Flagged);

        return terms.Count == 0 ? SearchQuery.All : terms.Aggregate((all, term) => all.And(term));
    }

    /// <summary>Whether an email that arrived at <paramref name="received"/> is in the search's time window, to the second.</summary>
    public static bool InWindow(EmailSearch search, DateTimeOffset received) =>
        (search.Since is not { } since || received >= since) && (search.Before is not { } before || received < before);

    private static SearchQuery? Party(string? named, IReadOnlyList<string> addresses, Func<string, SearchQuery> contains)
    {
        var values = (string.IsNullOrWhiteSpace(named) ? [] : new[] { named.Trim() })
            .Concat(addresses).Distinct(StringComparer.OrdinalIgnoreCase).Select(contains).ToList();
        return values.Count == 0 ? null : values.Aggregate((any, value) => any.Or(value));
    }
}
