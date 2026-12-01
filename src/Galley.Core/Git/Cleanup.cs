using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Git;

/// <summary>One worktree to remove, and its branch when that is safe to delete too.</summary>
public sealed record CleanupItem(
    string RepositoryRoot,
    string WorktreePath,
    string Branch,
    bool DeleteBranch,
    string Reason,
    IReadOnlyList<string> RunIds,
    long Bytes)
{
    /// <summary>
    /// The agent tools' own session records of this worktree (e.g. ~/.claude/projects/…): removed with it, since
    /// nothing can be resumed in a worktree that is gone and Galley keeps its own copy of every run's output.
    /// </summary>
    public IReadOnlyList<string> AgentRecords { get; init; } = [];

    /// <summary>An evaluation's worktree: a throwaway repeat, whose branch was never meant to be kept or pushed.</summary>
    public bool IsExperiment { get; init; }

    /// <summary>Files in the worktree that are not committed (changed or new): they are lost with it. Known after <see cref="CleanupPlan.InspectAsync"/>.</summary>
    public int Uncommitted { get; init; }

    /// <summary>Why the branch is kept although its ticket is merged (it has commits that are on no remote branch); null otherwise.</summary>
    public string? BranchKept { get; init; }
}

/// <summary>
/// What <c>galley clean</c> may remove. Deleting is the owner's decision (hard minimum), so this only builds
/// the list; <see cref="CleanupActions"/> carries it out after confirmation. Never touched: tickets that are
/// running or waiting for a decision. Removed: worktrees of merged or dropped tickets and of evaluations.
/// Deleted branches: merged ones (their work is in the base) and evaluation ones (experiments); a dropped
/// ticket keeps its branch, as Drop promises.
/// </summary>
public static class CleanupPlan
{
    /// <param name="agentRecords">Where the agent tools keep their own records of a working directory; null = they are left alone.</param>
    public static IReadOnlyList<CleanupItem> Build(
        IEnumerable<PlanItem> items, IEnumerable<RunSummary> projectRuns, Func<RunSummary, bool>? isHostAlive = null,
        Func<string, IReadOnlyList<string>>? agentRecords = null)
    {
        isHostAlive ??= HostProcess.IsAlive;
        agentRecords ??= _ => [];
        var runs = projectRuns.ToList();
        var result = new List<CleanupItem>();

        foreach (var item in items.Where(i => i.State is TicketState.Done or TicketState.Dropped))
        {
            var merged = item.State == TicketState.Done;
            var mergedBranch = item.LatestRun?.Branch;
            foreach (var group in runs.Where(r => r.TicketId == item.TicketId && r.EvaluationId is null).GroupBy(r => r.WorktreePath))
            {
                var deleteBranch = merged && group.First().Branch == mergedBranch;
                Add(result, group.ToList(), deleteBranch,
                    merged ? deleteBranch ? "merged" : "an earlier attempt of a merged ticket" : "dropped", isHostAlive, agentRecords);
            }
        }

        foreach (var group in runs.Where(r => r.EvaluationId is not null && (r.Status != RunStatus.Running || !isHostAlive(r))).GroupBy(r => r.WorktreePath))
        {
            Add(result, group.ToList(), deleteBranch: true, "evaluation run", isHostAlive, agentRecords, experiment: true);
        }

        return result;
    }

    /// <summary>
    /// Looks at what the log cannot know, before the owner is asked. The log says a ticket is merged; it does not
    /// say whether a later round ever reached GitHub, or whether work was left uncommitted in the worktree.
    /// So: a merged ticket's branch is deleted only when its last commit is on some remote branch (its own or the
    /// base); otherwise it is kept and that is said. And worktrees that hold uncommitted files are counted, so the
    /// question names what would be lost.
    /// </summary>
    public static async Task<IReadOnlyList<CleanupItem>> InspectAsync(IReadOnlyList<CleanupItem> items)
    {
        var inspected = new List<CleanupItem>();
        foreach (var item in items)
        {
            var uncommitted = 0;
            if (Directory.Exists(item.WorktreePath))
            {
                var (exit, status, _) = await GitCli.TryRunAsync(item.WorktreePath, "status", "--porcelain");
                uncommitted = exit == 0 ? status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;
            }

            string? kept = null;
            if (item.DeleteBranch && !item.IsExperiment && Directory.Exists(item.RepositoryRoot))
            {
                var (exit, remotes, _) = await GitCli.TryRunAsync(item.RepositoryRoot, "branch", "--remotes", "--contains", item.Branch);
                if (exit != 0 || remotes.Trim().Length == 0)
                {
                    kept = "its last commits are on no branch on GitHub";
                }
            }

            inspected.Add(item with { Uncommitted = uncommitted, DeleteBranch = item.DeleteBranch && kept is null, BranchKept = kept });
        }

        return inspected;
    }

    private static void Add(List<CleanupItem> result, IReadOnlyList<RunSummary> runs, bool deleteBranch, string reason, Func<RunSummary, bool> isHostAlive,
        Func<string, IReadOnlyList<string>> agentRecords, bool experiment = false)
    {
        if (runs.Any(r => r.Status == RunStatus.Running && isHostAlive(r)) // someone is still working in this worktree
            || runs[0] is not { WorktreePath: { } path, RepositoryRoot: { } root, Branch: { } branch }
            || !Directory.Exists(path))
        {
            return;
        }

        var records = agentRecords(path).Where(Directory.Exists).ToList();
        result.Add(new CleanupItem(root, path, branch, deleteBranch, reason, runs.Select(r => r.RunId).ToList(), SizeOf(path) + records.Sum(SizeOf))
        {
            AgentRecords = records,
            IsExperiment = experiment,
        });
    }

    private static long SizeOf(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public static string Describe(IReadOnlyCollection<CleanupItem> items)
    {
        var bytes = items.Sum(i => i.Bytes);
        var branches = items.Count(i => i.DeleteBranch);
        var records = items.Sum(i => i.AgentRecords.Count);
        return $"{items.Count} worktree{(items.Count == 1 ? "" : "s")} ({Size(bytes)}) and {branches} branch{(branches == 1 ? "" : "es")}"
            + (records > 0 ? $", with the agents' {records} session record{(records == 1 ? "" : "s")} of them" : "");
    }

    /// <summary>What the owner must know before he says yes: work that would be lost, and branches that are kept. Empty when there is nothing to say.</summary>
    public static string Warnings(IReadOnlyCollection<CleanupItem> items)
    {
        var dirty = items.Where(i => i.Uncommitted > 0).ToList();
        var kept = items.Where(i => i.BranchKept is not null).ToList();
        return (dirty.Count > 0
                ? $"{dirty.Count} of the worktrees hold{(dirty.Count == 1 ? "s" : "")} files that were never committed ({string.Join(", ", dirty.Select(i => $"{i.Branch}: {i.Uncommitted}"))}); they are LOST with the worktree. "
                : "")
            + (kept.Count > 0
                ? $"Kept, because {(kept.Count == 1 ? "its" : "their")} last commits are on no branch on GitHub (a round that was never pushed): {string.Join(", ", kept.Select(i => i.Branch))}. "
                : "");
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => FormattableString.Invariant($"{bytes / (double)(1L << 30):0.0} GB"),
        >= 1L << 20 => FormattableString.Invariant($"{bytes / (double)(1L << 20):0} MB"),
        _ => FormattableString.Invariant($"{bytes / 1024.0:0} KB"),
    };
}

/// <summary>Removes what the owner confirmed and records it, so views know the worktrees are gone.</summary>
public sealed class CleanupActions(IEventLog eventLog)
{
    /// <returns>Problems, one line each (the rest was removed).</returns>
    public async Task<IReadOnlyList<string>> RunAsync(IEnumerable<CleanupItem> items, string removedBy)
    {
        var problems = new List<string>();
        foreach (var item in items)
        {
            var (exit, _, error) = await GitCli.TryRunAsync(item.RepositoryRoot, "worktree", "remove", "--force", item.WorktreePath);
            if (exit != 0 && Directory.Exists(item.WorktreePath))
            {
                problems.Add($"{item.WorktreePath}: {error.Trim()}");
                continue;
            }

            await GitCli.TryRunAsync(item.RepositoryRoot, "worktree", "prune");
            foreach (var records in item.AgentRecords)
            {
                try
                {
                    if (Directory.Exists(records))
                    {
                        Directory.Delete(records, recursive: true);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{records}: {e.Message}");
                }
            }

            var branchDeleted = false;
            if (item.DeleteBranch)
            {
                var (branchExit, _, branchError) = await GitCli.TryRunAsync(item.RepositoryRoot, "branch", "-D", item.Branch);
                branchDeleted = branchExit == 0;
                if (!branchDeleted && !branchError.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{item.Branch}: {branchError.Trim()}");
                }
            }

            foreach (var runId in item.RunIds)
            {
                await eventLog.AppendAsync(new WorkspaceRemoved
                {
                    RunId = runId, Path = item.WorktreePath, Branch = item.Branch, BranchDeleted = branchDeleted, RemovedBy = removedBy,
                });
            }
        }

        return problems;
    }
}
