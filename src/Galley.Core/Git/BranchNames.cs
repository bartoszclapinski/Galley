using System.Text;
using System.Text.RegularExpressions;

namespace Galley.Core.Git;

/// <summary>The branch a run is asked to work on: a name, and whether it must be exactly that name.</summary>
/// <param name="Exact">
/// True for a name the owner chose: if it is taken the run does not start. False for a generated name: a
/// number is added until it is free.
/// </param>
public sealed record BranchChoice(string Name, bool Exact);

/// <summary>
/// Names of the branches tickets are done on. By default a ticket's branch says what it is
/// (<c>galley/T-002-cache-efficiency</c>); a project can set its own pattern (<c>"branch_pattern"</c> in
/// projects.json, e.g. <c>feat/{ticket}-{title}</c>), and the owner can name a ticket's branch himself.
/// </summary>
public static partial class BranchNames
{
    public const string DefaultPattern = "galley/{ticket}-{title}";

    private const int TitleLength = 40;

    /// <summary>The branch name a pattern gives for a ticket. <c>{ticket}</c> is the ticket's id, <c>{title}</c> its title in a few words.</summary>
    public static string FromPattern(string? pattern, string ticketId, string title)
    {
        pattern = string.IsNullOrWhiteSpace(pattern) ? DefaultPattern : pattern.Trim();
        var name = Clean(pattern
            .Replace("{ticket}", Words(ticketId, int.MaxValue, lower: false), StringComparison.OrdinalIgnoreCase)
            .Replace("{title}", Words(title, TitleLength, lower: true), StringComparison.OrdinalIgnoreCase));
        return name.Length > 0 ? name : Clean(DefaultPattern.Replace("{ticket}", Words(ticketId, int.MaxValue, lower: false)).Replace("{title}", "work"));
    }

    /// <summary>
    /// What the owner typed, made into a name git accepts: spaces become dashes, characters git forbids are
    /// dropped. Empty when nothing usable is left.
    /// </summary>
    public static string Clean(string? name)
    {
        var text = new StringBuilder();
        foreach (var c in (name ?? "").Trim())
        {
            text.Append(char.IsWhiteSpace(c) ? '-' : char.IsControl(c) || "~^:?*[]\\\"'<>|".Contains(c) ? '\0' : c);
        }

        var cleaned = text.ToString().Replace("\0", "").Replace("@{", "-");
        cleaned = Dots().Replace(cleaned, ".");
        cleaned = Slashes().Replace(cleaned, "/");
        cleaned = Dashes().Replace(cleaned, "-");
        // No part may start with a dot or end with ".lock"; the whole may not start or end with a slash, dot or dash.
        var parts = cleaned.Split('/')
            .Select(p => p.Trim('.', '-'))
            .Select(p => p.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ? p[..^".lock".Length] : p)
            .Where(p => p.Length > 0);
        return string.Join('/', parts);
    }

    /// <summary>Letters and digits of a text joined by dashes, at most <paramref name="max"/> characters, cut at a word.</summary>
    private static string Words(string text, int max, bool lower)
    {
        var words = NotWord().Split(lower ? text.ToLowerInvariant() : text).Where(w => w.Length > 0).ToList();
        var taken = new List<string>();
        var length = 0;
        foreach (var word in words)
        {
            if (taken.Count > 0 && length + 1 + word.Length > max)
            {
                break;
            }

            taken.Add(word.Length > max ? word[..max] : word);
            length += (taken.Count > 1 ? 1 : 0) + taken[^1].Length;
        }

        return string.Join('-', taken);
    }

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\.{2,}")]
    private static partial Regex Dots();

    [GeneratedRegex(@"/{2,}")]
    private static partial Regex Slashes();

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex Dashes();
}
