namespace Galley.Core.Tickets;

/// <summary>A piece of work. <see cref="Intent"/> lists checkable conditions that show it is really done.</summary>
public sealed record Ticket
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public IReadOnlyList<string> Intent { get; init; } = [];

    /// <summary>The Markdown body after the front matter, including the Intent section.</summary>
    public string Body { get; init; } = "";

    /// <summary>
    /// Front matter <c>security: true</c>: the work touches something an attacker cares about, so its reviewer goes
    /// through a security checklist besides the intent (see <see cref="Review.IntentReview.BuildPrompt"/>).
    /// </summary>
    public bool Security { get; init; }
}

/// <summary>
/// Reads a ticket from Markdown: a front matter block with <c>id</c> and <c>title</c>,
/// then a body whose <c>## Intent</c> section is a bullet list.
/// </summary>
public static class TicketParser
{
    public static Ticket Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            throw new FormatException("A ticket must start with a front matter block ('---').");
        }

        var end = Array.FindIndex(lines, 1, line => line.Trim() == "---");
        if (end < 0)
        {
            throw new FormatException("The ticket front matter is not closed with '---'.");
        }

        // A key that stands twice: the first one counts (the writer puts id and title first), and nothing throws.
        var fields = new Dictionary<string, string>();
        foreach (var parts in lines[1..end].Select(line => line.Split(':', 2)).Where(parts => parts.Length == 2))
        {
            fields.TryAdd(parts[0].Trim().ToLowerInvariant(), Unquote(parts[1].Trim()));
        }

        var body = lines[(end + 1)..];
        var id = Required(fields, "id");
        if (id.Length > 60 || id.Contains("..", StringComparison.Ordinal) || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            // It ends up in folder names (the run's log) and in the branch name.
            throw new FormatException($"The ticket id '{id}' cannot be used: letters, digits, '-', '_' and '.' only (for example T-012).");
        }

        return new Ticket
        {
            Id = id,
            Title = Required(fields, "title"),
            Intent = IntentLines(body),
            Body = string.Join("\n", body).Trim(),
            Security = fields.GetValueOrDefault("security")?.ToLowerInvariant() is "true" or "yes",
        };
    }

    public static async Task<Ticket> LoadAsync(string path, CancellationToken cancellationToken = default) =>
        Parse(await File.ReadAllTextAsync(path, cancellationToken));

    private static List<string> IntentLines(string[] body)
    {
        var start = Array.FindIndex(body, line => line.Trim().Equals("## Intent", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            return [];
        }

        return body.Skip(start + 1)
            .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            .Select(line => line[2..].Trim())
            .Where(line => line.Length > 0)
            .ToList();
    }

    private static string Required(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) && value.Length > 0
            ? value
            : throw new FormatException($"The ticket front matter has no '{key}'.");

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[1..^1]
            : value;
}
