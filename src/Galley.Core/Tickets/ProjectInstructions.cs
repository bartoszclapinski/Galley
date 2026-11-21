using System.Security.Cryptography;
using System.Text;

namespace Galley.Core.Tickets;

/// <summary>
/// The project's own instructions for agents, in <c>.galley/instructions.md</c> in its repository. Galley
/// adds them to every run's and reviewer's prompt, so they work the same for every agent (Claude Code,
/// Cursor) and are versioned in git: a change to them is a change like any other, through a pull request.
/// </summary>
public static class ProjectInstructions
{
    public const string RelativePath = ".galley/instructions.md";

    /// <summary>The instructions in a checkout (e.g. a run's worktree) and their version, or nulls when there are none.</summary>
    public static (string? Text, string? Version) Read(string checkout)
    {
        var path = Path.Combine(checkout, ".galley", "instructions.md");
        if (!File.Exists(path))
        {
            return (null, null);
        }

        var text = File.ReadAllText(path).Replace("\r\n", "\n").Trim();
        return text.Length == 0 ? (null, null) : (text, VersionOf(text));
    }

    /// <summary>A short content hash: runs with the same instructions share it, so their results can be compared.</summary>
    public static string VersionOf(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Trim())))[..12];
}
