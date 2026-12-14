using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Galley.Core.Tickets;

/// <summary>Writes a new ticket file into a project's backlog (.galley/tickets).</summary>
public static partial class TicketWriter
{
    /// <summary>Writes the ticket and returns its id; without an id the next free T-nnn is used.</summary>
    public static async Task<string> WriteAsync(string projectPath, string title, IReadOnlyList<string> intent, string? body, string? id = null, bool security = false)
    {
        var directory = TicketStore.Directory(projectPath);
        Directory.CreateDirectory(directory);
        var given = !string.IsNullOrWhiteSpace(id);
        if (given && !SafeId().IsMatch(id!.Trim()))
        {
            throw new InvalidOperationException($"'{id}' is not a usable ticket id (letters, digits and dashes, e.g. T-012).");
        }

        return await CreateAsync(directory, given ? id!.Trim() : null, "T", chosen => Text(chosen, title, intent, body, security));
    }

    /// <summary>
    /// Creates the ticket file under a free id and returns the id. The file is created, never overwritten: when
    /// two tickets are written at once and pick the same number, the second one takes the next.
    /// </summary>
    public static async Task<string> CreateAsync(string directory, string? id, string prefix, Func<string, string> text)
    {
        for (var attempt = 0; ; attempt++)
        {
            var chosen = id ?? NextId(directory, prefix);
            try
            {
                await using var file = new FileStream(Path.Combine(directory, chosen + ".md"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                await writer.WriteAsync(text(chosen));
                return chosen;
            }
            catch (IOException) when (id is null && attempt < 20 && File.Exists(Path.Combine(directory, chosen + ".md")))
            {
                // taken a moment ago: the next number
            }
            catch (IOException) when (id is not null && File.Exists(Path.Combine(directory, chosen + ".md")))
            {
                throw new InvalidOperationException($"Ticket {chosen} already exists.");
            }
        }
    }

    /// <summary>
    /// A title as one line of front matter: line breaks become spaces (a title with a line break would otherwise
    /// write further front-matter lines, for example a second id), double quotes become single ones.
    /// </summary>
    public static string OneLine(string title) =>
        string.Join(' ', title.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim().Replace("\"", "'");

    private static string Text(string id, string title, IReadOnlyList<string> intent, string? body, bool security)
    {
        var text = new StringBuilder()
            .AppendLine("---")
            .AppendLine($"id: {id}")
            .AppendLine($"title: \"{OneLine(title)}\"");
        if (security)
        {
            text.AppendLine("security: true");
        }

        text.AppendLine("---").AppendLine();
        if (!string.IsNullOrWhiteSpace(body))
        {
            text.AppendLine(body.Trim()).AppendLine();
        }

        if (intent.Count > 0)
        {
            text.AppendLine("## Intent");
            foreach (var line in intent.Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                text.AppendLine($"- {line.Trim()}");
            }
        }

        return text.ToString();
    }

    private static string NextId(string directory, string prefix)
    {
        var next = Directory.EnumerateFiles(directory, prefix + "-*.md")
            .Select(f => Regex.Match(Path.GetFileNameWithoutExtension(f), $@"^{Regex.Escape(prefix)}-(\d+)$"))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0).Max() + 1;
        return $"{prefix}-{next:000}";
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{0,40}$")]
    private static partial Regex SafeId();
}
