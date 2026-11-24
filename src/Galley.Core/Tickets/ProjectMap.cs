using System.Text;

namespace Galley.Core.Tickets;

/// <summary>
/// A map of the project for the agents that work on it, in <c>.galley/map.md</c> in the project's folder: what
/// the project is, how it is laid out, how to build and test it, its conventions. The Assistant writes it from the
/// code and the owner approves it; Galley adds it to every run's and reviewer's prompt, so an agent does not start
/// each ticket by finding its way around again. It is read from the project's own folder (not a run's worktree),
/// so it works as soon as it is saved, committed or not.
/// </summary>
public static class ProjectMap
{
    public const string RelativePath = ".galley/map.md";

    /// <summary>A map is an overview: past this it is cut in prompts, and the agents are told so.</summary>
    public const int MaxChars = 12_000;

    private static string PathIn(string projectRoot) => Path.Combine(projectRoot, ".galley", "map.md");

    public static bool Exists(string projectRoot) => File.Exists(PathIn(projectRoot));

    /// <summary>The project's map, or null when it has none (or it cannot be read just now).</summary>
    public static string? Read(string? projectRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(projectRoot) || !Exists(projectRoot))
            {
                return null;
            }

            var text = File.ReadAllText(PathIn(projectRoot)).Replace("\r\n", "\n").Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task WriteAsync(string projectRoot, string text)
    {
        Directory.CreateDirectory(Path.Combine(projectRoot, ".galley"));
        await File.WriteAllTextAsync(PathIn(projectRoot), text.Replace("\r\n", "\n").Trim() + "\n");
    }

    /// <summary>The map as a part of an agent's prompt; nothing without a map.</summary>
    public static void AppendTo(StringBuilder prompt, string? map)
    {
        if (string.IsNullOrWhiteSpace(map))
        {
            return;
        }

        var shown = map.Length > MaxChars ? map[..MaxChars] : map;
        prompt.AppendLine()
            .AppendLine($"A map of the project, written for agents (from {RelativePath}, given here; no need to open the file).")
            .AppendLine("It saves you finding your way around; it may lag behind the code, so where they differ the code is right:")
            .AppendLine(shown.Trim());
        if (shown.Length < map.Length)
        {
            prompt.AppendLine($"(The map was cut after {MaxChars} characters.)");
        }
    }
}
