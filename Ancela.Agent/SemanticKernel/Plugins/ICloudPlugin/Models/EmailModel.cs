namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>get_recent_emails' result: what it covered, so a count or "nothing new" is never a guess.</summary>
public class EmailListModel
{
    public required string Folder { get; init; }
    public required int EmailsInFolder { get; init; }
    public required int UnreadInFolder { get; init; }

    /// <summary>What the listing was narrowed to, in words ("from Sam (or a contact's address: …), since …"), or "everything".</summary>
    public required string Searched { get; init; }

    /// <summary>How many emails in the folder match; more than <see cref="Emails"/> holds when it was capped.</summary>
    public required int Matching { get; init; }

    /// <summary>The newest matching emails, at most 50.</summary>
    public required EmailModel[] Emails { get; init; }

    /// <summary>What the model should know to use this result: that it is capped, or what couldn't be read.</summary>
    public string? Note { get; init; }
}

public class EmailModel
{
    /// <summary>The email's id, its folder and IMAP UID (<see cref="ImapSearch.EmailId"/>); how <c>read_email</c> and the other one-email tools refer back to this email.</summary>
    public required string Id { get; init; }
    public required string Subject { get; init; }

    /// <summary>The sender as the user knows them: a contact's name if the address is a contact's, else the name in the email, with the address.</summary>
    public required string From { get; init; }

    /// <summary>The name the email itself gives, when it isn't the contact's name the user sees.</summary>
    public string? FromNameInEmail { get; init; }

    /// <summary>When it arrived, on the user's clock.</summary>
    public required DateTimeOffset Received { get; init; }
    public required string BodyPreview { get; init; }
    public required bool IsRead { get; init; }
    public bool IsFlagged { get; init; }
}
