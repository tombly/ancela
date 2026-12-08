using Ancela.Agent.Services;

namespace Ancela.Agent.Tests;

/// <summary>
/// A text's body before Twilio sends it: typographic punctuation made plain, so one curly
/// apostrophe doesn't send the whole text in UCS-2 (67-character segments instead of 153), and
/// the 1600-character cap.
/// </summary>
public class SmsTextTests
{
    // The GSM-7 basic alphabet, which Twilio sends in 153-character segments.
    private const string Gsm7 =
        "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";

    [Theory]
    [InlineData("It’s at 3 – don’t be late…", "It's at 3 - don't be late...")]
    [InlineData("“Buy milk” — done", "\"Buy milk\" - done")]
    [InlineData("• eggs\n• bread", "- eggs\n- bread")]
    [InlineData("10 am​", "10 am")]
    public void TypographicPunctuation_BecomesPlain(string reply, string sent)
    {
        Assert.Equal(sent, SmsText.ForSending(reply));
    }

    [Fact]
    public void ATypicalReply_StaysInTheSmsAlphabet()
    {
        var reply = "You’ve got 3 to‑dos — “call the bank” is due Friday…";

        Assert.All(SmsText.ForSending(reply), c => Assert.Contains(c, Gsm7));
    }

    [Fact]
    public void AnEmoji_IsLeftAsItIs()
    {
        Assert.Equal("Done \U0001F44D", SmsText.ForSending("Done \U0001F44D"));
    }

    [Fact]
    public void ALongReply_IsCutAtTheLimit_AfterThePunctuationIsMadePlain()
    {
        // Each ellipsis becomes three characters, so the cap must apply to the text as sent.
        var sent = SmsText.ForSending(new string('…', 1000));

        Assert.Equal(SmsText.MaxLength, sent.Length);
        Assert.EndsWith("... (truncated)", sent);
    }

    [Fact]
    public void AShortReply_IsUnchanged()
    {
        Assert.Equal("See you at 5.", SmsText.ForSending("See you at 5."));
    }
}
