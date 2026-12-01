using System.Text.RegularExpressions;

namespace Galley.Core.Review;

/// <summary>
/// Files an agent should not change in passing, because they decide how its own work is judged or how the
/// next agents behave: Galley's files in the repository (the instructions, the tickets) and whatever the
/// project adds ("protected" in projects.json, e.g. its test setup or CI). A change to them is not forbidden —
/// a ticket may ask for exactly that — but it is pointed out to the reviewer and to the owner before a merge,
/// so it cannot slip through inside a large diff.
/// </summary>
public static partial class ProtectedPaths
{
    /// <summary>
    /// Galley's own files, and the files that say what agents may do (<see cref="Git.ToolSettings"/>). Galley puts
    /// the latter back after every run, so they should never show up as changed; if they do, it must be seen.
    /// </summary>
    public static readonly IReadOnlyList<string> Always = [".galley/", .. Git.ToolSettings.Paths];

    /// <summary>The changed files that are protected. An entry ending in "/" protects a directory, any other one file.</summary>
    public static IReadOnlyList<string> Changed(IEnumerable<string> changedFiles, IReadOnlyList<string>? projectProtected = null)
    {
        var entries = Always.Concat(projectProtected ?? []).Select(Normalize).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return changedFiles
            .Select(Normalize)
            .Where(file => entries.Any(e => e.EndsWith('/') ? file.StartsWith(e, StringComparison.OrdinalIgnoreCase) : string.Equals(file, e, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The files a unified diff touches (both sides of a rename).</summary>
    public static IReadOnlyList<string> FilesInDiff(string diff) =>
        DiffHeader().Matches(diff).SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }).Distinct().ToList();

    private static string Normalize(string path) => path.Trim().Replace('\\', '/').TrimStart('/');

    [GeneratedRegex(@"^diff --git a/(.+?) b/(.+)$", RegexOptions.Multiline)]
    private static partial Regex DiffHeader();
}
