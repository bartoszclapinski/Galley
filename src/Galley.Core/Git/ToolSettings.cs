namespace Galley.Core.Git;

/// <summary>
/// The files in a repository that tell an agent what it may do and what to run by itself: Claude Code's and
/// Cursor's settings (permission rules, hooks) and the MCP server lists. An agent that could rewrite them in its
/// worktree would grant itself, the reviewer and every later round whatever it likes: a permission rule is a
/// shell without asking, and a hook is a command the agent's host runs by itself, even in a read-only session
/// (checked live with Claude Code 2.1.326 on 2026-12-01). Granting permissions is the owner's decision, so
/// what an agent did to these files is undone before anything else works in the worktree. A change to them is
/// the owner's to make, by hand.
/// </summary>
public static class ToolSettings
{
    /// <summary>Relative paths, with forward slashes.</summary>
    public static readonly IReadOnlyList<string> Paths =
    [
        ".claude/settings.json",
        ".claude/settings.local.json",
        ".mcp.json",
        ".cursor/cli.json",
        ".cursor/mcp.json",
        ".cursor/hooks.json",
    ];

    /// <summary>
    /// Puts every tool-settings file in the workspace back to what the base has (the commit the run's branch
    /// forked from, or the base branch as merged in since): changed ones are restored, new ones are removed,
    /// git-ignored ones included. Returns the paths that were put back; empty when the agent left them alone.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RevertAsync(RunWorkspace workspace)
    {
        if (!Directory.Exists(workspace.Path))
        {
            return [];
        }

        // What the files should be: the newest state of the base that is in the branch's history.
        var baseRef = await GitChanges.BaseRefAsync(workspace.RepositoryRoot, workspace.BaseBranch, workspace.BaseCommit);
        var (found, mergeBase, _) = await GitCli.TryRunAsync(workspace.Path, "merge-base", baseRef, "HEAD");
        var reference = found == 0 && mergeBase.Trim().Length > 0 ? mergeBase.Trim() : workspace.BaseCommit;

        var reverted = new List<string>();
        foreach (var path in Paths)
        {
            var file = Path.Combine(workspace.Path, path.Replace('/', Path.DirectorySeparatorChar));
            var inBase = (await GitCli.TryRunAsync(workspace.Path, "cat-file", "-e", $"{reference}:{path}")).ExitCode == 0;
            if (!inBase)
            {
                if (File.Exists(file))
                {
                    await GitCli.TryRunAsync(workspace.Path, "rm", "--cached", "--quiet", "--ignore-unmatch", "--", path); // if the agent added it to the index
                    File.Delete(file);
                    reverted.Add(path);
                }

                continue;
            }

            // In the base: any difference in the working tree (also a deletion) is undone.
            var same = File.Exists(file) && (await GitCli.TryRunAsync(workspace.Path, "diff", "--quiet", reference, "--", path)).ExitCode == 0;
            if (!same)
            {
                await GitCli.RunAsync(workspace.Path, "checkout", reference, "--", path);
                reverted.Add(path);
            }
        }

        return reverted;
    }

    /// <summary>One sentence for the run's record when something was put back.</summary>
    public static string Note(IReadOnlyList<string> reverted) =>
        $"The agent changed its own tool settings ({string.Join(", ", reverted)}); Galley put them back as they were. Such a change is yours to make by hand.";
}
