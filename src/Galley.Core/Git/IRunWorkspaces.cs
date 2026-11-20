namespace Galley.Core.Git;

/// <summary>An isolated place where one run works: a git worktree on its own branch.</summary>
public sealed record RunWorkspace(string RepositoryRoot, string Path, string Branch, string BaseRef, string BaseCommit);

public sealed record CommitInfo(string Commit, int FilesChanged, int Insertions, int Deletions);

/// <summary>Creates isolated workspaces for runs and records their results.</summary>
public interface IRunWorkspaces
{
    /// <summary>Creates a new worktree and branch for the run, starting from <paramref name="baseRef"/> (null = current HEAD).</summary>
    Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, CancellationToken cancellationToken = default);

    /// <summary>Commits every change in the workspace. Returns null when there is nothing to commit.</summary>
    Task<CommitInfo?> CommitAllAsync(RunWorkspace workspace, string message, CancellationToken cancellationToken = default);
}
