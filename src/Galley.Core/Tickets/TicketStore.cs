namespace Galley.Core.Tickets;

/// <summary>A ticket file, or why it could not be read.</summary>
public sealed record TicketFile(string Path, Ticket? Ticket, string? Error);

/// <summary>Reads a project's backlog: Markdown tickets in <c>&lt;repo&gt;/.galley/tickets</c>.</summary>
public static class TicketStore
{
    public static string Directory(string projectPath) => Path.Combine(projectPath, ".galley", "tickets");

    public static async Task<IReadOnlyList<TicketFile>> LoadAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        var directory = Directory(projectPath);
        if (!System.IO.Directory.Exists(directory))
        {
            return [];
        }

        var files = new List<TicketFile>();
        foreach (var path in System.IO.Directory.EnumerateFiles(directory, "*.md").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                files.Add(new TicketFile(path, await TicketParser.LoadAsync(path, cancellationToken), null));
            }
            catch (Exception e) when (e is FormatException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                files.Add(new TicketFile(path, null, e.Message));
            }
        }

        return files;
    }
}
