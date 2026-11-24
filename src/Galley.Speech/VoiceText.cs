using System.Text.RegularExpressions;

namespace Galley.Speech;

/// <summary>What to do with recognised speech: drop noise and phantom phrases, spot an approval, tidy text to read aloud.</summary>
public static partial class VoiceText
{
    /// <summary>Shorter presses are accidents.</summary>
    public static readonly TimeSpan MinimumLength = TimeSpan.FromMilliseconds(400);

    /// <summary>Quieter recordings are silence (RMS of samples in -1..1).</summary>
    public const double MinimumLoudness = 0.004;

    /// <summary>
    /// Whisper invents these on silence or noise (subtitles credits, polite endings). Seen alone, they are not
    /// what the owner said.
    /// </summary>
    private static readonly string[] Phantoms =
    [
        "dziękuję", "dziękuję za uwagę", "dziękuję bardzo", "napisy", "thank you", "thanks for watching", "you", "bye",
    ];

    /// <summary>
    /// A hint for the recogniser: words of Galley's world, so "ticket T-003 on Composer" is not heard as
    /// something that only sounds alike.
    /// </summary>
    public const string Vocabulary =
        "Galley, ticket T-001, ticket R-001, run, Claude, Claude Code, Cursor, Composer, Grok, Sonnet, Opus, Haiku, " +
        "pull request, PR, merge, send back, retro, reviewer, intent, worktree, branch, commit, check.";

    /// <summary>Words that approve the only waiting request.</summary>
    // Two words on purpose: speech recognition can "hear" a short word such as "tak" or "yes" in noise, and an
    // approval starts work that costs money. A phrase is far less likely to be made up.
    private static readonly string[] Approvals =
        ["tak zatwierdzam", "tak zatwierdź", "tak potwierdzam", "zatwierdzam prośbę", "yes approve", "yes approved", "yes i approve", "yes approve it"];

    private static readonly string[] BareYes = ["tak", "zatwierdź", "zatwierdzam", "potwierdzam", "approve", "yes", "ok", "okej"];

    /// <summary>What to say to approve, for hints.</summary>
    public const string ApprovalPhrase = "\"tak, zatwierdzam\" or \"yes, approve\"";

    public static bool IsSpeechLike(float[] samples, int sampleRate)
    {
        if (samples.Length < sampleRate * MinimumLength.TotalSeconds)
        {
            return false;
        }

        double sum = 0;
        foreach (var s in samples)
        {
            sum += s * s;
        }

        return Math.Sqrt(sum / samples.Length) >= MinimumLoudness;
    }

    /// <summary>The recognised text, trimmed, or null when it is empty or only a phantom phrase.</summary>
    public static string? Clean(string? recognised)
    {
        var text = Spaces().Replace(recognised ?? "", " ").Trim();
        var bare = Normalize(text);
        if (bare.Length == 0 || bare.StartsWith("napisy wykonane", StringComparison.Ordinal) || bare.StartsWith("napisy stworzone", StringComparison.Ordinal)
            || Phantoms.Contains(bare) || Bracketed().IsMatch(text))
        {
            return null;
        }

        return TicketIds().Replace(text, m => $"{char.ToUpperInvariant(m.Groups[1].Value[0])}-{m.Groups[2].Value}");
    }

    /// <summary>"Tak, zatwierdzam." or "Yes, approve": the owner approves by voice. A single word is not enough.</summary>
    public static bool IsApproval(string text) => Approvals.Contains(Normalize(text));

    /// <summary>A lone "tak", "yes", "approve"…: meant as an approval perhaps, but too easy to mishear to act on.</summary>
    public static bool IsBareYes(string text) => BareYes.Contains(Normalize(text));

    /// <summary>The language to read a text in: "pl" when it has Polish letters, else "en".</summary>
    public static string LanguageOf(string text) => text.Any(c => "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ".Contains(c)) ? "pl" : "en";

    /// <summary>Markdown out, so the voice does not read asterisks and backticks.</summary>
    public static string ForSpeaking(string text) =>
        Spaces().Replace(Separators().Replace(Markup().Replace(text, ""), " "), " ").Trim();

    private static string Normalize(string text) =>
        Spaces().Replace(new string(text.ToLowerInvariant().Where(c => char.IsLetter(c) || c == ' ').ToArray()), " ").Trim();

    /// <summary>"T003", "t 003", "T-3"... → "T-003"-like ids (T for tickets, R for retro tickets).</summary>
    [GeneratedRegex(@"\b([TtRr])[\s-]?(\d{1,4})\b")]
    private static partial Regex TicketIds();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>[Music], (applause) and similar sound descriptions.</summary>
    [GeneratedRegex(@"^\s*[\[\(*].*[\]\)*]\s*$")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"[|>]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"[*_`#]+")]
    private static partial Regex Markup();
}
