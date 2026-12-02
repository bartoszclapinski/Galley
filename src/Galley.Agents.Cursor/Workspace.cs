using System.Text.Json;
using System.Text.RegularExpressions;

namespace Galley.Agents.Cursor;

/// <summary>
/// Tells whether a Cursor tool call reaches outside the run's worktree. Every string in the call's arguments
/// is looked at, wherever it sits (nested objects, lists), not only arguments with names Galley has seen: a
/// new tool or a renamed argument must not pass unseen.
/// </summary>
internal static partial class Workspace
{
    /// <summary>
    /// Arguments whose name has one of these in it hold a file or directory: their value is a path whatever it
    /// looks like (a relative one counts from the workspace).
    /// </summary>
    private static readonly string[] PathWords = ["path", "directory", "dir", "file", "folder", "cwd", "root", "glob", "target"];

    /// <summary>
    /// Arguments that hold text, not a place: what is written into a file, and a shell command (commands are
    /// held by the allow rules, not by this watcher). Names without "_" and in lower case.
    /// </summary>
    private static readonly HashSet<string> TextKeys = new(StringComparer.Ordinal)
    {
        "content", "contents", "text", "oldstring", "newstring", "oldtext", "newtext", "streamcontent",
        "command", "prompt", "description", "explanation", "instructions",
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [GeneratedRegex(@"^[A-Za-z]:([\\/]|$)")]
    private static partial Regex DriveRooted();

    /// <summary>
    /// Paths in the tool call's arguments that lie outside <paramref name="workspace"/> (relative paths count
    /// from it). Cursor's own notes about this workspace (its chat transcripts in
    /// <c>~/.cursor/projects/&lt;workspace&gt;</c>) are not the owner's files and count as inside.
    /// </summary>
    /// <param name="alsoInside">Other directories that count as inside (what the Assistant may read).</param>
    public static IReadOnlyList<string> PathsOutside(string argumentsJson, string workspace, string? userHome = null, IReadOnlyList<string>? alsoInside = null)
    {
        var outside = new List<string>();
        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            string[] roots = [Normalize(workspace), CursorProjectDirectory(workspace, userHome), .. (alsoInside ?? []).Select(Normalize)];
            Visit(doc.RootElement, null);

            void Visit(JsonElement element, string? key)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.Object:
                        foreach (var property in element.EnumerateObject())
                        {
                            Visit(property.Value, property.Name);
                        }

                        break;
                    case JsonValueKind.Array:
                        foreach (var item in element.EnumerateArray())
                        {
                            Visit(item, key);
                        }

                        break;
                    case JsonValueKind.String when element.GetString() is { Length: > 0 } value:
                        bool? inside;
                        try
                        {
                            inside = FullPath(value, key, workspace, home) is { } full ? roots.Any(root => IsInside(full, root)) : null;
                        }
                        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException or IOException)
                        {
                            inside = false; // it was taken for a path and cannot be told where it points: not passed as inside
                        }

                        if (inside == false && !outside.Contains(value))
                        {
                            outside.Add(value);
                        }

                        break;
                }
            }
        }
        catch (JsonException)
        {
            // not arguments at all
        }

        return outside;
    }

    /// <summary>The place a value names, or null when it is not taken for a path.</summary>
    private static string? FullPath(string value, string? key, string workspace, string home)
    {
        var name = (key ?? "").Replace("_", "").ToLowerInvariant();
        if (TextKeys.Contains(name) || value.Length > 1024 || value.Contains('\n'))
        {
            return null;
        }

        var path = value;
        var certain = false; // it can only be a path
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = new Uri(path).LocalPath;
            certain = true;
        }
        else if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(home, path[1..].TrimStart('/', '\\'));
            certain = true;
        }
        else if (DriveRooted().IsMatch(path) || path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            certain = true;
        }

        var named = PathWords.Any(word => name.Contains(word, StringComparison.Ordinal));
        var climbs = !path.Any(char.IsWhiteSpace) && path.Split('/', '\\').Contains("..");
        if (!certain && !named && !climbs)
        {
            return null;
        }

        // A pattern ("src/**/*.cs", "C:/Users/**") reaches wherever its fixed beginning is.
        var wildcard = path.IndexOfAny(['*', '?', '[', '{']);
        if (wildcard >= 0)
        {
            var cut = path.LastIndexOfAny(['/', '\\'], wildcard);
            path = cut < 0 ? "" : path[..(cut + 1)];
        }

        return Normalize(path.Length == 0 ? workspace : Path.IsPathRooted(path) ? path : Path.Combine(workspace, path));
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
