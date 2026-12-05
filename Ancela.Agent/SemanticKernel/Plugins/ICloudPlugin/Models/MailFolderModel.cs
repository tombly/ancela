namespace Ancela.Agent.SemanticKernel.Plugins.ICloudPlugin;

/// <summary>One of the user's mail folders, with how many emails it holds and how many are unread.</summary>
public class MailFolderModel
{
    public required string Name { get; init; }
    public required int Emails { get; init; }
    public required int Unread { get; init; }
}
