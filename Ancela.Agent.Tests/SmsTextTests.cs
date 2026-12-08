using Ancela.Agent.Services;

namespace Ancela.Agent.Tests;

/// <summary>
/// A text's body before Twilio sends it: markdown's marks dropped, since a text shows them as
/// they are; typographic punctuation made plain, so one curly apostrophe doesn't send the whole
/// text in UCS-2 (67-character segments instead of 153); and the 1600-character cap.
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

    [Theory]
    [InlineData("Done #3, **Buy milk**.", "Done #3, Buy milk.")]
    [InlineData("1. **6:50 PM** — Your package has shipped", "1. 6:50 PM - Your package has shipped")]
    [InlineData("__Due today__: renew tags", "Due today: renew tags")]
    [InlineData("*Note*: closed Monday", "Note: closed Monday")]
    [InlineData("## Today\n* eggs\n  + bread", "Today\n- eggs\n  - bread")]
    [InlineData("Run `dotnet test` first", "Run dotnet test first")]
    [InlineData("See [the forecast](https://forecast.example/sf)", "See the forecast (https://forecast.example/sf)")]
    public void Markdown_LosesItsMarks_AndKeepsItsWords(string reply, string sent)
    {
        Assert.Equal(sent, SmsText.ForSending(reply));
    }

    [Theory]
    [InlineData("2 * 3 * 4 = 24")]
    [InlineData("2*3*4 = 24")]
    [InlineData("5**2 is 25")]
    [InlineData("my_file_name and snake_case")]
    [InlineData("#3 is done")]
    [InlineData("- eggs\n- bread")]
    public void TextThatOnlyLooksLikeMarkdown_IsUnchanged(string reply)
    {
        Assert.Equal(reply, SmsText.ForSending(reply));
    }

    [Theory]
    [InlineData("High 63°F, low 41°F", "High 63F, low 41F")]
    [InlineData("Turn it 90° left", "Turn it 90 degrees left")]
    public void Degrees_BecomePlain(string reply, string sent)
    {
        Assert.Equal(sent, SmsText.ForSending(reply));
    }

    [Fact]
    public void ATypicalReply_StaysInTheSmsAlphabet()
    {
        var reply = "You’ve got 3 to‑dos — “call the bank” is due Friday… High **63°F**.";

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
