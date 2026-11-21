using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Galley.Core.Tickets;

/// <summary>Writes a new ticket file into a project's backlog (.galley/tickets).</summary>
public static partial class TicketWriter
{
    /// <summary>Writes the ticket and returns its id; without an id the next free T-nnn is used.</summary>
    public static async Task<string> WriteAsync(string projectPath, string title, IReadOnlyList<string> intent, string? body, string? id = null)
    {
        var directory = TicketStore.Directory(projectPath);
        Directory.CreateDirectory(directory);
        id = string.IsNullOrWhiteSpace(id) ? NextId(directory) : id.Trim();
        if (!SafeId().IsMatch(id))
        {
            throw new InvalidOperationException($"'{id}' is not a usable ticket id (letters, digits and dashes, e.g. T-012).");
        }

        var path = Path.Combine(directory, id + ".md");
        if (File.Exists(path))
        {
            throw new InvalidOperationException($"Ticket {id} already exists.");
        }

        var text = new StringBuilder()
            .AppendLine("---")
            .AppendLine($"id: {id}")
            .AppendLine($"title: \"{title.Trim().Replace("\"", "'")}\"")
            .AppendLine("---")
            .AppendLine();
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

        await File.WriteAllTextAsync(path, text.ToString());
        return id;
    }

    private static string NextId(string directory)
    {
        var next = Directory.EnumerateFiles(directory, "T-*.md")
            .Select(f => TicketNumber().Match(Path.GetFileNameWithoutExtension(f)))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0).Max() + 1;
        return $"T-{next:000}";
    }

    [GeneratedRegex(@"^T-(\d+)$")]
    private static partial Regex TicketNumber();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{0,40}$")]
    private static partial Regex SafeId();
}
