namespace Galley.Core.Git;

/// <summary>
/// Where a project's new runs start: the project's base branch as it is on GitHub right now, not whatever
/// happens to be checked out in the project folder (which may be an old or a working branch, or behind what
/// was merged on GitHub). Every run still gets its own branch; this is only where that branch forks off and
/// where its pull request goes. The project folder itself is never touched: only origin's refs are fetched.
/// </summary>
public static class ProjectBase
{
    /// <summary>
    /// The ref to start from ("origin/main"), freshly fetched; null when the repository has no origin (runs then
    /// start from HEAD, as a local-only project must) or origin cannot be reached and has never been fetched.
    /// </summary>
    /// <param name="configured">The project's "base_branch" setting; null = origin's default branch.</param>
    /// <exception cref="GitException">The configured branch does not exist on origin.</exception>
    public static async Task<string?> RemoteRefAsync(string repositoryPath, string? configured)
    {
        if (!Directory.Exists(repositoryPath) || (await GitCli.TryRunAsync(repositoryPath, "remote", "get-url", "origin")).ExitCode != 0)
        {
            return null;
        }

        var branch = string.IsNullOrWhiteSpace(configured) ? await DefaultBranchAsync(repositoryPath) : configured.Trim();
        if (branch is null)
        {
            return null;
        }

        var fetch = await GitCli.TryRunAsync(repositoryPath, "fetch", "--quiet", "origin", branch);
        var known = (await GitCli.TryRunAsync(repositoryPath, "rev-parse", "--verify", "--quiet", $"origin/{branch}^{{commit}}")).ExitCode == 0;
        if (!known && !string.IsNullOrWhiteSpace(configured))
        {
            throw new GitException($"The project's base branch '{branch}' was not found on origin ({fetch.Stderr.Trim()}). Check \"base_branch\" in projects.json.");
        }

        return known ? "origin/" + branch : null; // offline: the last fetched state is the best there is
    }

    /// <summary>Commits on the checked-out branch that origin's base does not have: they will not be in a run started from the base.</summary>
    public static async Task<int> UnpushedAsync(string repositoryPath, string remoteRef)
    {
        var (exitCode, count, _) = await GitCli.TryRunAsync(repositoryPath, "rev-list", "--count", $"{remoteRef}..HEAD");
        return exitCode == 0 && int.TryParse(count.Trim(), out var n) ? n : 0;
    }

    /// <summary>origin's default branch: asked from origin, else as last recorded locally.</summary>
    private static async Task<string?> DefaultBranchAsync(string repositoryPath)
    {
        const string Heads = "refs/heads/";
        var (exitCode, output, _) = await GitCli.TryRunAsync(repositoryPath, "ls-remote", "--symref", "origin", "HEAD");
        if (exitCode == 0)
        {
            // "ref: refs/heads/main\tHEAD"
            var line = output.Split('\n').FirstOrDefault(l => l.StartsWith("ref: " + Heads, StringComparison.Ordinal));
            if (line is not null)
            {
                return line["ref: ".Length..].Split('\t', ' ')[0][Heads.Length..].Trim();
            }
        }

        var (recorded, head, _) = await GitCli.TryRunAsync(repositoryPath, "symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD");
        return recorded == 0 && head.Trim().StartsWith("origin/", StringComparison.Ordinal) ? head.Trim()["origin/".Length..] : null;
    }
}
