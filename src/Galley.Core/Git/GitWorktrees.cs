using System.Text.RegularExpressions;

namespace Galley.Core.Git;

/// <summary>
/// Workspaces as git worktrees kept outside the repository, in
/// <c>&lt;root&gt;/&lt;repo-name&gt;/&lt;run-id&gt;</c>, each on branch <c>galley/&lt;run-id&gt;</c>.
/// Never deletes anything: removing worktrees and branches is the owner's decision.
/// </summary>
public sealed partial class GitWorktrees(string worktreesRoot) : IRunWorkspaces
{
    public Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, CancellationToken cancellationToken = default) =>
        CreateAsync(runId, repositoryPath, baseRef, choice: null, cancellationToken);

    public async Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, BranchChoice? choice, CancellationToken cancellationToken = default)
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
        if (baseRef is not null && baseRef.StartsWith(RemotePrefix, StringComparison.Ordinal))
        {
            // Based on what is on GitHub now (e.g. a ticket that waited for others to be merged there): bring it in first.
            await GitCli.TryRunAsync(root, "fetch", "--quiet", "origin", baseRef[RemotePrefix.Length..]);
        }

        var baseName = baseRef ?? "HEAD";
        var baseCommit = await GitCli.RunAsync(root, "rev-parse", "--verify", baseName + "^{commit}");

        var safeRunId = Safe(runId);
        var branch = choice is null ? "galley/" + safeRunId : await FreeBranchAsync(root, choice);
        var path = Path.Combine(worktreesRoot, Safe(Path.GetFileName(root)), safeRunId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        await GitCli.RunAsync(root, "worktree", "add", "-b", branch, path, baseCommit);
        return new RunWorkspace(root, path, branch, baseName, baseCommit, await BranchNameAsync(root, baseRef));
    }

    public async Task<IReadOnlyList<string>> RevertToolSettingsAsync(RunWorkspace workspace)
    {
        try
        {
            return await ToolSettings.RevertAsync(workspace);
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
        {
            throw new GitException($"could not put the tool settings back ({e.Message})");
        }
    }

    public async Task<string?> HeadAsync(RunWorkspace workspace)
    {
        if (!Directory.Exists(workspace.Path))
        {
            return null;
        }

        var (exitCode, head, _) = await GitCli.TryRunAsync(workspace.Path, "rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        return exitCode == 0 && head.Trim().Length > 0 ? head.Trim() : null;
    }

    public async Task<CommitInfo?> CommitAllAsync(RunWorkspace workspace, string message, CancellationToken cancellationToken = default)
    {
        var conflicted = await UnmergedFilesAsync(workspace.Path);
        var stillMarked = conflicted.Where(f => HasConflictMarkers(System.IO.Path.Combine(workspace.Path, f))).ToList();
        if (stillMarked.Count > 0)
        {
            throw new GitException($"Conflicts are not resolved in: {string.Join(", ", stillMarked)}");
        }

        await GitCli.RunAsync(workspace.Path, "add", "--all");
        var merging = (await GitCli.TryRunAsync(workspace.Path, "rev-parse", "-q", "--verify", "MERGE_HEAD")).ExitCode == 0;
        if (!merging && (await GitCli.RunAsync(workspace.Path, "status", "--porcelain")).Length == 0)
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

    public async Task<IReadOnlyList<string>> MergeBaseBranchAsync(RunWorkspace workspace, string baseBranch, CancellationToken cancellationToken = default)
    {
        await GitCli.RunAsync(workspace.Path, "fetch", "--quiet", "origin", baseBranch);
        var (hasEmail, _, _) = await GitCli.TryRunAsync(workspace.Path, "config", "user.email");
        string[] identity = hasEmail == 0 ? [] : ["-c", "user.name=Galley", "-c", "user.email=galley@localhost"];
        var (exitCode, _, stderr) = await GitCli.TryRunAsync(workspace.Path, [.. identity, "merge", "--no-edit", "--no-ff", "origin/" + baseBranch]);
        if (exitCode == 0)
        {
            return [];
        }

        var conflicts = await UnmergedFilesAsync(workspace.Path);
        return conflicts.Count > 0
            ? conflicts
            : throw new GitException($"Merging origin/{baseBranch} failed: {stderr.Trim()}");
    }

    private static async Task<IReadOnlyList<string>> UnmergedFilesAsync(string path) =>
        // -z: names as they are. Without it git quotes a name with other than plain letters ("za\305\274..."), the
        // file is then not found, and a file that is not found would count as resolved.
        (await GitCli.RunAsync(path, "diff", "--name-only", "-z", "--diff-filter=U"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool HasConflictMarkers(string file) =>
        File.Exists(file) && File.ReadLines(file).Any(line =>
            line.StartsWith("<<<<<<< ", StringComparison.Ordinal) || line.StartsWith(">>>>>>> ", StringComparison.Ordinal));

    /// <summary>The branch name behind a ref ("HEAD" → the checked-out branch); null for a detached commit.</summary>
    private const string RemotePrefix = "origin/";

    /// <summary>The chosen name when it is free; a generated name gets a number until it is. Taken = a local branch or one known on origin.</summary>
    private static async Task<string> FreeBranchAsync(string root, BranchChoice choice)
    {
        if (choice.Name.Length == 0 || (await GitCli.TryRunAsync(root, "check-ref-format", "--branch", choice.Name)).ExitCode != 0)
        {
            throw new GitException($"'{choice.Name}' is not a valid branch name.");
        }

        async Task<bool> TakenAsync(string name) =>
            (await GitCli.TryRunAsync(root, "rev-parse", "--verify", "--quiet", "refs/heads/" + name)).ExitCode == 0
            || (await GitCli.TryRunAsync(root, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/" + name)).ExitCode == 0;

        if (!await TakenAsync(choice.Name))
        {
            return choice.Name;
        }

        if (choice.Exact)
        {
            throw new GitException($"The branch '{choice.Name}' already exists. Choose another name for this ticket's branch.");
        }

        for (var n = 2; ; n++)
        {
            if (!await TakenAsync($"{choice.Name}-{n}"))
            {
                return $"{choice.Name}-{n}";
            }
        }
    }

    private static async Task<string?> BranchNameAsync(string root, string? baseRef)
    {
        if (baseRef is not null && baseRef.StartsWith(RemotePrefix, StringComparison.Ordinal))
        {
            return baseRef[RemotePrefix.Length..]; // the branch itself, as pull requests name it
        }

        var (exitCode, name, _) = await GitCli.TryRunAsync(root, "rev-parse", "--abbrev-ref", baseRef ?? "HEAD");
        return exitCode == 0 && name.Length > 0 && name != "HEAD" ? name : null;
    }

    private static string Safe(string name) => UnsafeChars().Replace(name, "-");

    private static int Number(string shortStat, string word)
    {
        var match = Regex.Match(shortStat, $@"(\d+) {word}");
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    public async Task<string> DiffAsync(RunWorkspace workspace, CancellationToken cancellationToken = default)
    {
        var baseRef = await GitChanges.BaseRefAsync(workspace.RepositoryRoot, workspace.BaseBranch, workspace.BaseCommit);
        return await GitChanges.DiffAsync(workspace.RepositoryRoot, baseRef, workspace.Branch);
    }

    public Task<string> DiffSinceAsync(RunWorkspace workspace, string commit, CancellationToken cancellationToken = default) =>
        GitChanges.DiffAsync(workspace.RepositoryRoot, commit, workspace.Branch);

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();
}
