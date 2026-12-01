namespace Galley.Core.Git;

/// <summary>An isolated place where one run works: a git worktree on its own branch.</summary>
public sealed record RunWorkspace(string RepositoryRoot, string Path, string Branch, string BaseRef, string BaseCommit, string? BaseBranch = null);

public sealed record CommitInfo(string Commit, int FilesChanged, int Insertions, int Deletions);

/// <summary>Creates isolated workspaces for runs and records their results.</summary>
public interface IRunWorkspaces
{
    /// <summary>Creates a new worktree and branch for the run, starting from <paramref name="baseRef"/> (null = current HEAD).</summary>
    Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, CancellationToken cancellationToken = default);

    /// <summary>The same, on a branch with the given name (null = a name made from the run's id).</summary>
    /// <exception cref="GitException">The name is not a valid branch name, or it must be exact and is taken.</exception>
    Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, BranchChoice? branch, CancellationToken cancellationToken = default) =>
        CreateAsync(runId, repositoryPath, baseRef, cancellationToken);

    /// <summary>
    /// Undoes what an agent did to the files that say what agents may do (see <see cref="ToolSettings"/>).
    /// Returns the paths that were put back.
    /// </summary>
    Task<IReadOnlyList<string>> RevertToolSettingsAsync(RunWorkspace workspace) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>The commit the workspace's branch stands at now, or null when it cannot be told.</summary>
    Task<string?> HeadAsync(RunWorkspace workspace) => Task.FromResult<string?>(null);

    /// <summary>
    /// Commits every change in the workspace (also completing a merge in progress). Returns null when
    /// there is nothing to commit. Refuses to commit files that still contain conflict markers.
    /// </summary>
    Task<CommitInfo?> CommitAllAsync(RunWorkspace workspace, string message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the latest <paramref name="baseBranch"/> from origin and merges it into the workspace's
    /// branch. Returns the files left with conflicts (empty when the merge went through cleanly).
    /// </summary>
    Task<IReadOnlyList<string>> MergeBaseBranchAsync(RunWorkspace workspace, string baseBranch, CancellationToken cancellationToken = default);

    /// <summary>The unified diff of everything the workspace's branch changed compared with its base branch.</summary>
    Task<string> DiffAsync(RunWorkspace workspace, CancellationToken cancellationToken = default);

    /// <summary>The unified diff of what the branch changed since a commit of its own (the end of the previous round).</summary>
    Task<string> DiffSinceAsync(RunWorkspace workspace, string commit, CancellationToken cancellationToken = default) => Task.FromResult("");
}
