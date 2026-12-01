using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Git;

/// <summary>Real git: worktrees and branches that the clean-up may or may not remove.</summary>
public sealed class CleanupTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "galley-clean-tests", Guid.NewGuid().ToString("N"));
    private readonly List<RunEvent> _log = [];
    private string Repo => Path.Combine(_root, "repo");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repo);
        await Git(Repo, "init", "--quiet", "-b", "main");
        await Git(Repo, "config", "user.email", "owner@example.com");
        await Git(Repo, "config", "user.name", "Owner");
        await File.WriteAllTextAsync(Path.Combine(Repo, "a.txt"), "a\n");
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "init");
    }

    public Task DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        return Task.CompletedTask;
    }

    private async Task<RunSummary> Worktree(string runId, string ticket, RunStatus status = RunStatus.Completed, string? evaluation = null)
    {
        var path = Path.Combine(_root, "wt", runId);
        await Git(Repo, "worktree", "add", "--quiet", "-b", "galley/" + runId, path, "main");
        await File.WriteAllTextAsync(Path.Combine(path, "work.txt"), new string('x', 2048));
        return new RunSummary
        {
            RunId = runId, TicketId = ticket, TicketTitle = ticket, Agent = "claude-code", WorkingDirectory = Repo, RepositoryRoot = Repo,
            WorktreePath = path, Branch = "galley/" + runId, Status = status, StartedAt = DateTimeOffset.UtcNow, EvaluationId = evaluation,
        };
    }

    private static PlanItem Item(string ticket, TicketState state, RunSummary latest) =>
        new() { TicketId = ticket, Title = ticket, State = state, LatestRun = latest };

    [Fact]
    public async Task Before_the_question_the_plan_is_checked_against_git_work_never_pushed_keeps_its_branch_and_uncommitted_files_are_counted()
    {
        // An origin that has main and the pushed round of T-1; T-2's last round never reached it.
        var origin = Path.Combine(_root, "origin.git");
        await Git(_root, "init", "--quiet", "--bare", "-b", "main", origin);
        await Git(Repo, "remote", "add", "origin", origin);
        await Git(Repo, "push", "--quiet", "origin", "main");
        var pushed = await Worktree("r1", "T-1");
        await Git(pushed.WorktreePath!, "add", "--all");
        await Git(pushed.WorktreePath!, "commit", "--quiet", "-m", "work");
        await Git(Repo, "push", "--quiet", "origin", pushed.Branch!);
        await Git(Repo, "fetch", "--quiet", "origin");
        var unpushed = await Worktree("r2", "T-2");
        await Git(unpushed.WorktreePath!, "add", "--all");
        await Git(unpushed.WorktreePath!, "commit", "--quiet", "-m", "a round that was never pushed");
        await File.WriteAllTextAsync(Path.Combine(unpushed.WorktreePath!, "left-behind.txt"), "not committed");
        var experiment = await Worktree("e1", "T-1", evaluation: "eval-1");

        var plan = await CleanupPlan.InspectAsync(CleanupPlan.Build(
            [Item("T-1", TicketState.Done, pushed), Item("T-2", TicketState.Done, unpushed)], [pushed, unpushed, experiment], _ => true));

        var one = plan.Single(i => i.Branch == pushed.Branch);
        Assert.True(one.DeleteBranch); // its last commit is on GitHub
        Assert.Equal(0, one.Uncommitted);
        var two = plan.Single(i => i.Branch == unpushed.Branch);
        Assert.False(two.DeleteBranch); // kept: nothing else holds that round
        Assert.NotNull(two.BranchKept);
        Assert.Equal(1, two.Uncommitted);
        Assert.True(plan.Single(i => i.Branch == experiment.Branch).DeleteBranch); // an experiment is not held to this

        var warnings = CleanupPlan.Warnings(plan);
        Assert.Contains("never committed", warnings);
        Assert.Contains(unpushed.Branch!, warnings);

        await new CleanupActions(new ListLog(_log)).RunAsync(plan, "test");
        Assert.Contains(unpushed.Branch!, await Git(Repo, "branch", "--list", unpushed.Branch!)); // still there
        Assert.Equal("", await Git(Repo, "branch", "--list", pushed.Branch!));
    }

    [Fact]
    public async Task Only_finished_work_is_listed_and_only_merged_or_evaluation_branches_are_deleted()
    {
        var merged = await Worktree("m1", "T-1");
        var olderAttempt = await Worktree("m0", "T-1");
        var dropped = await Worktree("d1", "T-2");
        var waiting = await Worktree("w1", "T-3");
        var running = await Worktree("r1", "T-4", RunStatus.Running);
        var evaluation = await Worktree("e1", "T-1", evaluation: "eval-1");
        var items = new[]
        {
            Item("T-1", TicketState.Done, merged), Item("T-2", TicketState.Dropped, dropped),
            Item("T-3", TicketState.NeedsYou, waiting), Item("T-4", TicketState.Running, running),
        };

        var plan = CleanupPlan.Build(items, [olderAttempt, merged, dropped, waiting, running, evaluation], _ => true);

        // An evaluation run whose process died is a leftover too; one that is still going on is not.
        var stuck = evaluation with { RunId = "e2", Status = RunStatus.Running, WorktreePath = evaluation.WorktreePath, Branch = "galley/e2" };
        Assert.Equal("evaluation run", Assert.Single(CleanupPlan.Build([], [stuck], _ => false)).Reason);
        Assert.Empty(CleanupPlan.Build([], [stuck], _ => true));

        Assert.Equal(
            [("galley/m0", false, "an earlier attempt of a merged ticket"), ("galley/m1", true, "merged"), ("galley/d1", false, "dropped"), ("galley/e1", true, "evaluation run")],
            plan.Select(p => (p.Branch, p.DeleteBranch, p.Reason)));
        Assert.All(plan, p => Assert.True(p.Bytes >= 2048));
        Assert.StartsWith("4 worktrees (", CleanupPlan.Describe(plan));
        Assert.EndsWith(" KB) and 2 branches", CleanupPlan.Describe(plan));
    }

    [Fact]
    public async Task The_agents_own_session_records_of_a_worktree_go_with_it_and_no_others()
    {
        var merged = await Worktree("m1", "T-1");
        var waiting = await Worktree("w1", "T-2");
        string Records(string worktree) => Path.Combine(_root, "agent-home", "projects", Path.GetFileName(worktree));
        foreach (var worktree in new[] { merged.WorktreePath!, waiting.WorktreePath! })
        {
            Directory.CreateDirectory(Records(worktree));
            await File.WriteAllTextAsync(Path.Combine(Records(worktree), "session.jsonl"), new string('t', 4096));
        }

        var plan = CleanupPlan.Build(
            [Item("T-1", TicketState.Done, merged), Item("T-2", TicketState.NeedsYou, waiting)], [merged, waiting],
            agentRecords: worktree => [Records(worktree), Path.Combine(_root, "agent-home", "projects", "never-existed")]);

        var item = Assert.Single(plan);
        Assert.Equal([Records(merged.WorktreePath!)], item.AgentRecords); // only what exists, only for the worktree that goes
        Assert.True(item.Bytes >= 2048 + 4096);
        Assert.Contains("with the agents' 1 session record", CleanupPlan.Describe(plan));

        Assert.Empty(await new CleanupActions(new ListLog(_log)).RunAsync(plan, "test"));

        Assert.False(Directory.Exists(Records(merged.WorktreePath!)));
        Assert.True(Directory.Exists(Records(waiting.WorktreePath!))); // a ticket that waits keeps everything
    }

    [Fact]
    public async Task Cleaning_removes_the_worktrees_deletes_only_the_chosen_branches_and_records_it()
    {
        var merged = await Worktree("m1", "T-1");
        var dropped = await Worktree("d1", "T-2");
        var plan = CleanupPlan.Build([Item("T-1", TicketState.Done, merged), Item("T-2", TicketState.Dropped, dropped)], [merged, dropped]);

        var problems = await new CleanupActions(new ListLog(_log)).RunAsync(plan, "test");

        Assert.Empty(problems);
        Assert.False(Directory.Exists(merged.WorktreePath));
        Assert.False(Directory.Exists(dropped.WorktreePath));
        var branches = await Git(Repo, "branch", "--list", "galley/*");
        Assert.DoesNotContain("galley/m1", branches);
        Assert.Contains("galley/d1", branches); // a dropped ticket keeps its branch
        Assert.Equal([("m1", true), ("d1", false)], _log.OfType<WorkspaceRemoved>().Select(e => (e.RunId, e.BranchDeleted)));

        var projection = new RunsProjection();
        projection.Apply(new StoredEvent(1, new RunStarted { RunId = "m1", TicketId = "T-1", TicketTitle = "x", Agent = "a", WorkingDirectory = Repo }));
        projection.Apply(new StoredEvent(2, new WorktreeCreated { RunId = "m1", RepositoryRoot = Repo, Path = merged.WorktreePath!, Branch = "galley/m1", BaseRef = "HEAD", BaseCommit = "c" }));
        projection.Apply(new StoredEvent(3, _log.OfType<WorkspaceRemoved>().First()));
        Assert.Equal((null, true), (projection.Find("m1")!.WorktreePath, projection.Find("m1")!.WorktreeRemoved));
    }

    private sealed class ListLog(List<RunEvent> events) : IEventLog
    {
        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            events.Add(@event);
            return Task.FromResult((long)events.Count);
        }

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<StoredEvent>();
        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<StoredEvent>();
    }

    private static Task<string> Git(string dir, params string[] args) => GitCli.RunAsync(dir, args);
}
