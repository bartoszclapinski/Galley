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
    long Bytes);

/// <summary>
/// What <c>galley clean</c> may remove. Deleting is the owner's decision (hard minimum), so this only builds
/// the list; <see cref="CleanupActions"/> carries it out after confirmation. Never touched: tickets that are
/// running or waiting for a decision. Removed: worktrees of merged or dropped tickets and of evaluations.
/// Deleted branches: merged ones (their work is in the base) and evaluation ones (experiments); a dropped
/// ticket keeps its branch, as Drop promises.
/// </summary>
public static class CleanupPlan
{
    public static IReadOnlyList<CleanupItem> Build(IEnumerable<PlanItem> items, IEnumerable<RunSummary> projectRuns, Func<RunSummary, bool>? isHostAlive = null)
    {
        isHostAlive ??= HostProcess.IsAlive;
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
                    merged ? deleteBranch ? "merged" : "an earlier attempt of a merged ticket" : "dropped", isHostAlive);
            }
        }

        foreach (var group in runs.Where(r => r.EvaluationId is not null && (r.Status != RunStatus.Running || !isHostAlive(r))).GroupBy(r => r.WorktreePath))
        {
            Add(result, group.ToList(), deleteBranch: true, "evaluation run", isHostAlive);
        }

        return result;
    }

    private static void Add(List<CleanupItem> result, IReadOnlyList<RunSummary> runs, bool deleteBranch, string reason, Func<RunSummary, bool> isHostAlive)
    {
        if (runs.Any(r => r.Status == RunStatus.Running && isHostAlive(r)) // someone is still working in this worktree
            || runs[0] is not { WorktreePath: { } path, RepositoryRoot: { } root, Branch: { } branch }
            || !Directory.Exists(path))
        {
            return;
        }

        result.Add(new CleanupItem(root, path, branch, deleteBranch, reason, runs.Select(r => r.RunId).ToList(), SizeOf(path)));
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
        return $"{items.Count} worktree{(items.Count == 1 ? "" : "s")} ({Size(bytes)}) and {branches} branch{(branches == 1 ? "" : "es")}";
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
