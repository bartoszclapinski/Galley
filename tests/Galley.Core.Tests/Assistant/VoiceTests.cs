using Galley.Speech;

namespace Galley.Core.Tests.Assistant;

public sealed class VoiceTests
{
    private static float[] Tone(double seconds, float amplitude) =>
        Enumerable.Range(0, (int)(16_000 * seconds)).Select(i => amplitude * MathF.Sin(i * 0.05f)).ToArray();

    [Fact]
    public void Short_presses_and_silence_are_not_speech()
    {
        Assert.False(VoiceText.IsSpeechLike(Tone(0.2, 0.3f), 16_000));
        Assert.False(VoiceText.IsSpeechLike(Tone(2, 0.001f), 16_000));
        Assert.True(VoiceText.IsSpeechLike(Tone(1, 0.1f), 16_000));
    }

    [Theory]
    [InlineData(" Dziękuję. ", null)]
    [InlineData("Napisy wykonane przez społeczność Amara.org", null)]
    [InlineData("[Muzyka]", null)]
    [InlineData("   ", null)]
    [InlineData("Uruchom tyket T003 na Composerze", "Uruchom tyket T-003 na Composerze")]
    [InlineData("Wyślij r 1 do oceny", "Wyślij R-1 do oceny")]
    [InlineData("Ile to trwa? Około 5 minut, a test 2 przeszedł", "Ile to trwa? Około 5 minut, a test 2 przeszedł")]
    [InlineData("Dziękuję, uruchom T-001", "Dziękuję, uruchom T-001")]
    public void Recognised_text_drops_phantoms_and_tidies_ticket_ids(string recognised, string? expected) =>
        Assert.Equal(expected, VoiceText.Clean(recognised));

    [Theory]
    [InlineData("Tak, zatwierdzam.", true)]
    [InlineData("tak  zatwierdź!", true)]
    [InlineData("Yes, approve.", true)]
    [InlineData("Tak.", false)] // one short word is too easy to mishear
    [InlineData("Zatwierdź!", false)]
    [InlineData("approve", false)]
    [InlineData("Tak, ale najpierw pokaż plan", false)]
    [InlineData("Nie", false)]
    public void Only_the_two_word_phrase_approves(string text, bool approval) => Assert.Equal(approval, VoiceText.IsApproval(text));

    [Theory]
    [InlineData("Tak.", true)]
    [InlineData("yes", true)]
    [InlineData("Tak, zatwierdzam.", false)]
    [InlineData("Tak, uruchom T-001", false)]
    public void A_lone_yes_is_told_apart_from_a_message(string text, bool bare) => Assert.Equal(bare, VoiceText.IsBareYes(text));

    [Fact]
    public void Answers_are_read_without_markdown() =>
        Assert.Equal("Run T-001: completed, check passed", VoiceText.ForSpeaking("**Run** `T-001`: completed,\n check passed"));

    [Fact]
    public void The_reading_voice_follows_the_language_of_the_text()
    {
        Assert.Equal("en", VoiceText.LanguageOf("T-002 is the one to merge first."));
        Assert.Equal("pl", VoiceText.LanguageOf("Najpierw scal T-002, potem zaktualizuj gałąź."));
    }
}
