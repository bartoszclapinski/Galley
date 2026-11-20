using System.Text.RegularExpressions;

namespace Galley.Core.Git;

/// <summary>
/// Workspaces as git worktrees kept outside the repository, in
/// <c>&lt;root&gt;/&lt;repo-name&gt;/&lt;run-id&gt;</c>, each on branch <c>galley/&lt;run-id&gt;</c>.
/// Never deletes anything: removing worktrees and branches is the owner's decision.
/// </summary>
public sealed partial class GitWorktrees(string worktreesRoot) : IRunWorkspaces
{
    public async Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(repositoryPath))
        {
            throw new GitException($"Directory does not exist: {repositoryPath}");
        }

        var (exitCode, root, _) = await GitCli.TryRunAsync(repositoryPath, "rev-parse", "--show-toplevel");
        if (exitCode != 0)
        {
            throw new GitException($"Not a git repository: {repositoryPath}. Runs work in a git worktree, so the project must be a git repository.");
        }

        root = Path.GetFullPath(root);
        var baseName = baseRef ?? "HEAD";
        var baseCommit = await GitCli.RunAsync(root, "rev-parse", "--verify", baseName + "^{commit}");

        var safeRunId = Safe(runId);
        var branch = "galley/" + safeRunId;
        var path = Path.Combine(worktreesRoot, Safe(Path.GetFileName(root)), safeRunId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        await GitCli.RunAsync(root, "worktree", "add", "-b", branch, path, baseCommit);
        return new RunWorkspace(root, path, branch, baseName, baseCommit);
    }

    public async Task<CommitInfo?> CommitAllAsync(RunWorkspace workspace, string message, CancellationToken cancellationToken = default)
    {
        await GitCli.RunAsync(workspace.Path, "add", "--all");
        if ((await GitCli.RunAsync(workspace.Path, "status", "--porcelain")).Length == 0)
        {
            return null;
        }

        // Use the owner's identity when git has one; otherwise sign as Galley so the commit still happens.
        var (hasEmail, _, _) = await GitCli.TryRunAsync(workspace.Path, "config", "user.email");
        string[] identity = hasEmail == 0 ? [] : ["-c", "user.name=Galley", "-c", "user.email=galley@localhost"];
        await GitCli.RunAsync(workspace.Path, [.. identity, "commit", "--quiet", "-m", message]);

        var commit = await GitCli.RunAsync(workspace.Path, "rev-parse", "HEAD");
        var stat = await GitCli.RunAsync(workspace.Path, "diff", "--shortstat", workspace.BaseCommit, "HEAD");
        return new CommitInfo(commit, Number(stat, "file"), Number(stat, "insertion"), Number(stat, "deletion"));
    }

    private static string Safe(string name) => UnsafeChars().Replace(name, "-");

    private static int Number(string shortStat, string word)
    {
        var match = Regex.Match(shortStat, $@"(\d+) {word}");
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();
}
