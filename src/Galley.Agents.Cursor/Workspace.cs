using System.Text.Json;

namespace Galley.Agents.Cursor;

/// <summary>Tells whether a Cursor tool call reaches outside the run's worktree.</summary>
internal static class Workspace
{
    /// <summary>Argument names that hold a file or directory in Cursor's tool calls.</summary>
    private static readonly string[] PathKeys = ["path", "filePath", "file_path", "targetDirectory", "directory", "workingDirectory", "targetFile", "cwd"];

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Paths in the tool call's arguments that lie outside <paramref name="workspace"/> (relative paths count
    /// from it). Cursor's own notes about this workspace (its chat transcripts in
    /// <c>~/.cursor/projects/&lt;workspace&gt;</c>) are not the owner's files and count as inside.
    /// </summary>
    /// <param name="alsoInside">Other directories that count as inside (what the Assistant may read).</param>
    public static IReadOnlyList<string> PathsOutside(string argumentsJson, string workspace, string? userHome = null, IReadOnlyList<string>? alsoInside = null)
    {
        var outside = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return outside;
            }

            string[] roots = [Normalize(workspace), CursorProjectDirectory(workspace, userHome), .. (alsoInside ?? []).Select(Normalize)];
            foreach (var key in PathKeys)
            {
                if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } path)
                {
                    var full = Normalize(Path.IsPathRooted(path) ? path : Path.Combine(workspace, path));
                    if (!roots.Any(root => IsInside(full, root)))
                    {
                        outside.Add(path);
                    }
                }
            }
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            // not a tool call with paths we understand
        }

        return outside;
    }

    /// <summary>
    /// Where Cursor keeps its own data for a workspace: C:\a\b.c → ~/.cursor/projects/C-a-b-c (the drive colon
    /// dropped, every other character that is not a letter or digit turned into "-").
    /// </summary>
    internal static string CursorProjectDirectory(string workspace, string? userHome = null)
    {
        var joined = string.Join('-', Normalize(workspace)
            .Replace(":", "")
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
        var name = new string(joined.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Normalize(Path.Combine(home, ".cursor", "projects", name));
    }

    private static bool IsInside(string path, string root) =>
        string.Equals(path, root, PathComparison)
        || path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar)));
}
