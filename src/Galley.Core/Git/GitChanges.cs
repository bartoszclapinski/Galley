namespace Galley.Core.Git;

/// <summary>One changed file of a run. Added/deleted are null for binary files.</summary>
public sealed record FileChange(string Path, int? Added, int? Deleted);

/// <summary>What a run's branch changed compared with where it started.</summary>
public static class GitChanges
{
    /// <summary>Changed files between the merge base of <paramref name="baseRef"/> and the branch.</summary>
    public static async Task<IReadOnlyList<FileChange>> FilesAsync(string repositoryRoot, string baseRef, string branch)
    {
        // --no-renames: a moved or renamed file is listed as the old path deleted and the new one added. With rename
        // detection git writes such an entry in another shape (an empty path, then the two names), and a file that
        // is not in this list is invisible to everything that asks "was a protected file touched?".
        var numstat = await GitCli.RunAsync(repositoryRoot, "diff", "--numstat", "--no-renames", "-z", $"{baseRef}...{branch}");
        var changes = new List<FileChange>();
        foreach (var entry in numstat.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('\t', 3);
            if (parts.Length == 3)
            {
                changes.Add(new FileChange(parts[2], Count(parts[0]), Count(parts[1])));
            }
        }

        return changes;
    }

    /// <summary>
    /// What to compare a run's branch with: the remote base branch when it exists (it may have moved on
    /// and been merged into the run's branch), else the local base branch, else the commit the run started from.
    /// </summary>
    public static async Task<string> BaseRefAsync(string repositoryRoot, string? baseBranch, string baseCommit)
    {
        foreach (var candidate in baseBranch is null ? [] : new[] { "origin/" + baseBranch, baseBranch })
        {
            if ((await GitCli.TryRunAsync(repositoryRoot, "rev-parse", "--verify", "--quiet", candidate + "^{commit}")).ExitCode == 0)
            {
                return candidate;
            }
        }

        return baseCommit;
    }

    /// <summary>
    /// Brings origin/&lt;base&gt; up to date, so comparisons see what was merged on GitHub meanwhile. Only the
    /// remote-tracking ref moves; no branch or worktree is touched. Without a remote, or offline, nothing happens.
    /// </summary>
    public static async Task FetchBaseAsync(string repositoryRoot, string? baseBranch)
    {
        if (baseBranch is null || !Directory.Exists(repositoryRoot))
        {
            return;
        }

        if ((await GitCli.TryRunAsync(repositoryRoot, "remote", "get-url", "origin")).ExitCode == 0)
        {
            await GitCli.TryRunAsync(repositoryRoot, "fetch", "--quiet", "origin", baseBranch);
        }
    }

    /// <summary>The unified diff of one file (empty for binary files).</summary>
    public static Task<string> FileDiffAsync(string repositoryRoot, string baseRef, string branch, string path) =>
        GitCli.RunAsync(repositoryRoot, "diff", "--no-color", $"{baseRef}...{branch}", "--", path);

    /// <summary>The unified diff of the whole branch.</summary>
    public static Task<string> DiffAsync(string repositoryRoot, string baseRef, string branch) =>
        GitCli.RunAsync(repositoryRoot, "diff", "--no-color", $"{baseRef}...{branch}");

    private static int? Count(string value) => int.TryParse(value, out var n) ? n : null;
}
