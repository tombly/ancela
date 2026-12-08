using System.Text.RegularExpressions;
using Twilio;
using Twilio.Rest.Api.V2010;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace Ancela.Agent.Services;

/// <summary>
/// A DI-friendly wrapper around <see cref="TwilioClient"/>.
/// </summary>
public class SmsService
{
    private readonly string _twilioPhoneNumber;

    public SmsService()
    {
        _twilioPhoneNumber = Environment.GetEnvironmentVariable("TWILIO_PHONE_NUMBER") ?? throw new Exception("TWILIO_PHONE_NUMBER not set");
        var twilioAccountSid = Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID") ?? throw new Exception("TWILIO_ACCOUNT_SID not set");
        var twilioAuthToken = Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN") ?? throw new Exception("TWILIO_AUTH_TOKEN not set");

        TwilioClient.Init(twilioAccountSid, twilioAuthToken);
    }

    public virtual async Task Send(string phoneNumbers, string message)
    {
        var body = SmsText.ForSending(message);

        foreach (var phoneNumber in phoneNumbers.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            await MessageResource.CreateAsync(
                from: new PhoneNumber(_twilioPhoneNumber),
                to: new PhoneNumber(phoneNumber),
                body: body);
        }
    }

    /// <summary>
    /// Fetches the Twilio account status (e.g. "active", "suspended") — the self-check's
    /// outbound-SMS probe. Inbound delivery needs no probe: receiving the message proved it.
    /// </summary>
    public virtual async Task<string> CheckAccountStatusAsync()
    {
        var account = await AccountResource.FetchAsync();
        return account.Status.ToString();
    }

}

/// <summary>
/// What a text's body becomes before Twilio sends it: plain text in the SMS alphabet, at most
/// 1600 characters.
/// </summary>
public static class SmsText
{
    // Twilio rejects message bodies longer than 1600 characters, so cap the body
    // and mark it when content is dropped rather than letting the send throw.
    public const int MaxLength = 1600;
    private const string TruncationSuffix = "... (truncated)";

    // One character outside the SMS alphabet (GSM-7) sends the whole text in UCS-2, whose
    // segments hold 67 characters instead of 153, and the model's typographic punctuation was
    // all it took: 74 of the 109 texts sent in the 30 days to 2026-12-05 went as UCS-2, and a
    // 963-character reply with seven curly apostrophes went as 15 segments instead of 7 and took
    // 34 s to arrive. These have plain equivalents; anything else (an emoji, an accent outside
    // GSM-7) is left as it is.
    private static readonly (string From, string To)[] Plain =
    [
        ("\u2018", "'"), ("\u2019", "'"), ("\u201A", "'"), ("\u201B", "'"), ("\u2032", "'"),
        ("\u201C", "\""), ("\u201D", "\""), ("\u201E", "\""), ("\u201F", "\""), ("\u2033", "\""),
        ("\u2010", "-"), ("\u2011", "-"), ("\u2012", "-"), ("\u2013", "-"), ("\u2014", "-"), ("\u2015", "-"), ("\u2212", "-"),
        ("\u2026", "..."),
        ("\u2022", "-"), ("\u00B7", "-"),
        ("\u00A0", " "), ("\u202F", " "), ("\u2009", " "), ("\u200A", " "),
        ("\u200B", ""), ("\uFEFF", ""),
        // The weather's degrees, in 4 of the 34 texts after the punctuation above went plain.
        ("\u00B0F", "F"), ("\u00B0C", "C"), ("\u00B0", " degrees"),
    ];

    // A text shows no formatting, so markdown arrives as its marks, and **bold** reads as literal
    // asterisks: 17 of the 34 replies from 2026-12-05 to 12-07 had it (21 of 257 in the two
    // months before). Each rule keeps the words and drops the marks.
    private static readonly (Regex Pattern, string Replacement)[] Markdown =
    [
        // **bold** and __bold__
        (new(@"\*\*(?=\S)(.+?)(?<=\S)\*\*"), "$1"),
        (new(@"(?<!\w)__(?=\S)(.+?)(?<=\S)__(?!\w)"), "$1"),
        // *italic*, but not the asterisks in 2 * 3 * 4 or 2*3
        (new(@"(?<![\w*])\*(?=[^\s*])([^*\n]+?)(?<=\S)\*(?![\w*])"), "$1"),
        // `code`
        (new(@"`([^`\n]+)`"), "$1"),
        // # A heading
        (new(@"(?m)^[ \t]*#{1,6}[ \t]+"), ""),
        // * a bullet, + a bullet
        (new(@"(?m)^([ \t]*)[*+][ \t]+"), "$1- "),
        // [text](url)
        (new(@"\[([^\]\n]+)\]\((https?://[^)\s]+)\)"), "$1 ($2)"),
    ];

    public static string ForSending(string message)
    {
        foreach (var (pattern, replacement) in Markdown)
        {
            message = pattern.Replace(message, replacement);
        }
        foreach (var (from, to) in Plain)
        {
            message = message.Replace(from, to, StringComparison.Ordinal);
        }
        return message.Length <= MaxLength
            ? message
            : message[..(MaxLength - TruncationSuffix.Length)].TrimEnd() + TruncationSuffix;
    }
}
