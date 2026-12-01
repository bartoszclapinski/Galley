using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Git;

/// <summary>A ticket whose work is not merged or dropped yet: its branch and what it changed.</summary>
public sealed record OpenWork(string TicketId, string Title, RunSummary Run, IReadOnlyList<string> Files, IReadOnlyList<string> BaseConflicts)
{
    public bool IsRunning => Run.Status == RunStatus.Running;

    /// <summary>
    /// Why this ticket could not be compared with the base (git could not do the merge test, or its branch or
    /// worktree could not be read); null when it was. An empty <see cref="BaseConflicts"/> then means "not known",
    /// not "merges cleanly".
    /// </summary>
    public string? NotCompared { get; init; }

    /// <summary>Ready to merge: the check passed (or there is none) and the reviewer found every intent line met.</summary>
    public bool IsReady => Run.Status == RunStatus.Completed && Run.Check?.Passed != false
        && (Run.Review is not { Error: null } review || review.Intent.All(v => v.Status == IntentStatus.Met));

    public int Size => Run.Insertions + Run.Deletions;
}

/// <summary>Two open tickets that change the same files, and whether merging both would conflict.</summary>
public sealed record Overlap(string TicketA, string TicketB, IReadOnlyList<string> SharedFiles, IReadOnlyList<string>? ConflictFiles)
{
    /// <summary>A merge test found conflicts (null = not tested, e.g. one of them is still running).</summary>
    public bool Conflicts => ConflictFiles is { Count: > 0 };

    public string Other(string ticketId) => ticketId == TicketA ? TicketB : TicketA;
}

/// <summary>What is open in a project and how it overlaps.</summary>
public sealed record OverlapMap(IReadOnlyList<OpenWork> Open, IReadOnlyList<Overlap> Overlaps)
{
    public static readonly OverlapMap Empty = new([], []);

    public IEnumerable<Overlap> Of(string ticketId) => Overlaps.Where(o => o.TicketA == ticketId || o.TicketB == ticketId);

    public OpenWork? Work(string ticketId) => Open.FirstOrDefault(w => w.TicketId == ticketId);

    /// <summary>
    /// Which of two conflicting tickets to merge first: the ready one; if both or neither are ready, the smaller
    /// change (it is easier for the other to absorb); then the older. The other is updated with the base afterwards.
    /// </summary>
    public string? MergeFirst(Overlap overlap)
    {
        if (!overlap.Conflicts || Work(overlap.TicketA) is not { } a || Work(overlap.TicketB) is not { } b)
        {
            return null;
        }

        return MergeComparer.Compare(a, b) <= 0 ? a.TicketId : b.TicketId;
    }

    /// <summary>
    /// One order for all tickets that conflict with another: the same rule as <see cref="MergeFirst"/>, so it never
    /// contradicts the advice for a pair. Merge them in this order, updating each later one with the base.
    /// </summary>
    public IReadOnlyList<string> MergeOrder() =>
        Open.Where(w => Of(w.TicketId).Any(o => o.Conflicts)).Order(MergeComparer).Select(w => w.TicketId).ToList();

    private static readonly Comparer<OpenWork> MergeComparer = Comparer<OpenWork>.Create((a, b) =>
        a.IsReady != b.IsReady ? (a.IsReady ? -1 : 1)
        : a.Size != b.Size ? a.Size.CompareTo(b.Size)
        : a.Run.StartedAt.CompareTo(b.Run.StartedAt));
}

/// <summary>
/// Finds overlapping work between a project's open tickets: changed files of each branch (live from the worktree
/// while a run is going), and a merge test of each overlapping pair with <c>git merge-tree</c>, which merges in
/// memory and touches no files. Results are cached by commit, so repeating it is cheap.
/// </summary>
public sealed class OverlapDetector
{
    private readonly Dictionary<string, IReadOnlyList<string>> _files = [];
    private readonly Dictionary<string, IReadOnlyList<string>?> _merges = [];
    private readonly Dictionary<string, DateTimeOffset> _fetched = [];

    /// <summary>How often the remote base branch is fetched at most (each fetch is a network call).</summary>
    public TimeSpan FetchInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>States whose branch is still open work.</summary>
    public static bool IsOpen(TicketState state) =>
        state is TicketState.Running or TicketState.NeedsYou or TicketState.InReview or TicketState.Failed or TicketState.Stopped or TicketState.Abandoned;

    public async Task<OverlapMap> FindAsync(IEnumerable<PlanItem> items, CancellationToken cancellationToken = default)
    {
        var open = new List<OpenWork>();
        foreach (var item in items.Where(i => IsOpen(i.State)))
        {
            if (item.LatestRun is not { Branch: not null, RepositoryRoot: not null, BaseCommit: not null } run)
            {
                continue;
            }

            try
            {
                await FetchBaseAsync(run.RepositoryRoot, run.BaseBranch);
                var baseRef = await GitChanges.BaseRefAsync(run.RepositoryRoot, run.BaseBranch, run.BaseCommit);
                var running = run.Status == RunStatus.Running;
                var files = running ? await LiveFilesAsync(run, baseRef) : await CommittedFilesAsync(run, baseRef);
                var baseConflicts = running || files.Count == 0 ? [] : await MergeTestAsync(run.RepositoryRoot, baseRef, run.Branch);
                open.Add(new OpenWork(item.TicketId, item.Title, run, files, baseConflicts ?? [])
                {
                    NotCompared = baseConflicts is null ? "git could not test the merge with the base branch" : null,
                });
            }
            catch (GitException e)
            {
                // A worktree or branch that cannot be read: the ticket stays on the map, marked as not compared.
                // Left out, it would read as "no overlaps", and a missing result must never look like a pass.
                open.Add(new OpenWork(item.TicketId, item.Title, run, [], []) { NotCompared = e.Message });
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        var overlaps = new List<Overlap>();
        for (var i = 0; i < open.Count; i++)
        {
            for (var j = i + 1; j < open.Count; j++)
            {
                var (a, b) = (open[i], open[j]);
                var shared = a.Files.Intersect(b.Files, StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal).ToList();
                if (shared.Count == 0)
                {
                    continue;
                }

                var conflicts = a.IsRunning || b.IsRunning ? null : await MergeTestAsync(a.Run.RepositoryRoot!, a.Run.Branch!, b.Run.Branch!);
                overlaps.Add(new Overlap(a.TicketId, b.TicketId, shared, conflicts));
            }
        }

        return new OverlapMap(open, overlaps);
    }

    /// <summary>A base that was merged into on GitHub has moved: without a fetch, "conflicts with the base" would never show.</summary>
    private async Task FetchBaseAsync(string repositoryRoot, string? baseBranch)
    {
        var key = $"{repositoryRoot}|{baseBranch}";
        if (_fetched.TryGetValue(key, out var at) && DateTimeOffset.UtcNow - at < FetchInterval)
        {
            return;
        }

        _fetched[key] = DateTimeOffset.UtcNow;
        await GitChanges.FetchBaseAsync(repositoryRoot, baseBranch);
    }

    private async Task<IReadOnlyList<string>> CommittedFilesAsync(RunSummary run, string baseRef)
    {
        var head = await GitCli.RunAsync(run.RepositoryRoot!, "rev-parse", run.Branch!);
        var key = $"{head}|{baseRef}";
        if (!_files.TryGetValue(key, out var files))
        {
            files = (await GitChanges.FilesAsync(run.RepositoryRoot!, baseRef, run.Branch!)).Select(c => c.Path).ToList();
            _files[key] = files;
        }

        return files;
    }

    /// <summary>A running agent's changes so far: committed on the branch plus what it has in the worktree.</summary>
    private static async Task<IReadOnlyList<string>> LiveFilesAsync(RunSummary run, string baseRef)
    {
        if (run.WorktreePath is not { } worktree || !Directory.Exists(worktree))
        {
            return [];
        }

        var mergeBase = await GitCli.RunAsync(worktree, "merge-base", baseRef, "HEAD");
        var changed = await GitCli.RunAsync(worktree, "diff", "--name-only", "--no-renames", "-z", mergeBase); // a rename counts as both paths
        var added = await GitCli.RunAsync(worktree, "ls-files", "--others", "--exclude-standard", "-z");
        return changed.Split('\0').Concat(added.Split('\0'))
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Files that would conflict when merging <paramref name="left"/> and <paramref name="right"/>; null when git cannot tell.</summary>
    private async Task<IReadOnlyList<string>?> MergeTestAsync(string repositoryRoot, string left, string right)
    {
        var heads = await GitCli.RunAsync(repositoryRoot, "rev-parse", left, right);
        var key = heads.Replace('\n', '|');
        if (_merges.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var (exit, stdout, _) = await GitCli.TryRunAsync(repositoryRoot, "merge-tree", "--write-tree", "--name-only", "--no-messages", left, right);
        IReadOnlyList<string>? conflicts = exit switch
        {
            0 => [],
            1 => stdout.Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList(), // first line: the tree
            _ => null,
        };
        _merges[key] = conflicts;
        return conflicts;
    }
}
