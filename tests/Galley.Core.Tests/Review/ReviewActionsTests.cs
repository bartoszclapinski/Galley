using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Review;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Review;

public sealed class ReviewActionsTests
{
    private readonly ListLog _log = new();
    private readonly FakeGitHub _github = new();

    /// <summary>Where the run's branch stands in the project folder, as far as these tests are concerned (null = the branch is gone).</summary>
    private string? _localHead;

    private ReviewActions Actions => new(_log, _github, _ => Task.FromResult(_localHead));

    private static RunSummary Finished(string? baseBranch = "main") => new()
    {
        RunId = "T-1-run", TicketId = "T-1", TicketTitle = "Add sub", Agent = "claude-code", Model = "haiku",
        WorkingDirectory = "/repo", RepositoryRoot = "/repo", Branch = "galley/T-1-run", BaseBranch = baseBranch,
        StartedAt = DateTimeOffset.UtcNow, Status = RunStatus.Completed, Summary = "Added sub(a, b).", CostUsd = 0.01m,
    };

    private static PlanItem Item(RunSummary run, int? pr = null, TicketState state = TicketState.NeedsYou) => new()
    {
        TicketId = "T-1", Title = "Add sub", State = state, Intent = ["sub(5, 3) == 2"], LatestRun = run, RunCount = 1,
        TotalCostUsd = 0.01m, PullRequestNumber = pr,
    };

    [Fact]
    public async Task Opening_a_pull_request_pushes_the_branch_and_records_both_steps()
    {
        var pr = await Actions.OpenPullRequestAsync(Item(Finished()));

        Assert.Equal(12, pr.Number);
        Assert.Equal(["galley/T-1-run"], _github.Pushed);
        var opened = Assert.Single(_github.Opened);
        Assert.Equal(("galley/T-1-run", "main", "T-1: Add sub"), (opened.Branch, opened.Base, opened.Title));
        Assert.Contains("- [ ] sub(5, 3) == 2", opened.Body);
        Assert.Contains("Added sub(a, b).", opened.Body);
        Assert.Collection(_log.Events,
            e => Assert.IsType<BranchPushed>(e),
            e => Assert.Equal(12, Assert.IsType<PullRequestOpened>(e).Number));
    }

    [Fact]
    public void The_description_ticks_intent_the_reviewer_found_met_and_shows_the_check_and_findings()
    {
        var run = Finished() with
        {
            Check = new CheckFinished { RunId = "T-1-run", Command = "pytest -q", Passed = false, ExitCode = 1, DurationMs = 1500, Output = "1 failed" },
            Review = new ReviewFinished
            {
                RunId = "T-1-run", Agent = "claude-code", Model = "sonnet", Summary = "Close.",
                Intent = [new IntentVerdict { Line = "sub(5, 3) == 2", Status = IntentStatus.Met, Reason = "calc.py:5" }],
                Findings = ["No negative test."],
            },
        };

        var body = ReviewActions.Description(Item(run));

        Assert.Contains("- [x] sub(5, 3) == 2 — _met: calc.py:5_", body);
        Assert.Contains("`pytest -q` **failed** (1.5 s)", body);
        Assert.Contains("1 failed", body);
        Assert.Contains("## Review (sonnet)", body);
        Assert.Contains("- No negative test.", body);
    }

    [Fact]
    public async Task Without_a_known_base_branch_the_repository_default_is_used()
    {
        await Actions.OpenPullRequestAsync(Item(Finished(baseBranch: null)));

        Assert.Equal("trunk", _github.Opened.Single().Base);
    }

    [Fact]
    public async Task A_run_started_from_a_branch_that_is_gone_from_github_goes_into_the_default_branch()
    {
        _github.GoneBranches.Add("fix/old"); // merged and deleted on GitHub; the project folder still had it checked out

        await Actions.OpenPullRequestAsync(Item(Finished(baseBranch: "fix/old")));

        Assert.Equal("trunk", _github.Opened.Single().Base);
        var opened = Assert.Single(_log.Events.OfType<PullRequestOpened>());
        Assert.Equal("trunk", opened.BaseBranch);

        // From then on that is the run's base: merging the base in, comparing, the merge question.
        var projection = new RunsProjection();
        long sequence = 0;
        projection.Apply(new StoredEvent(++sequence, new RunStarted { RunId = opened.RunId, TicketId = "T-1", TicketTitle = "t", Agent = "claude-code", WorkingDirectory = "/p" }));
        projection.Apply(new StoredEvent(++sequence, new WorktreeCreated { RunId = opened.RunId, RepositoryRoot = "/p", Path = "/w", Branch = "galley/x", BaseRef = "HEAD", BaseCommit = "abc", BaseBranch = "fix/old" }));
        Assert.Equal("fix/old", projection.Find(opened.RunId)?.BaseBranch);
        projection.Apply(new StoredEvent(++sequence, opened));
        Assert.Equal("trunk", projection.Find(opened.RunId)?.BaseBranch);
    }

    [Fact]
    public async Task A_project_without_a_github_repository_cannot_open_pull_requests()
    {
        _github.Repository = null;

        var error = await Assert.ThrowsAsync<GitException>(() => Actions.OpenPullRequestAsync(Item(Finished())));

        Assert.Contains("no GitHub repository", error.Message);
        Assert.Empty(_github.Pushed);
    }

    [Fact]
    public async Task A_merge_is_held_to_what_was_judged_also_when_the_last_round_committed_nothing()
    {
        // The round committed nothing itself (the agent had nothing to change, or git merged the base cleanly):
        // the head recorded at its end is what was checked and reviewed.
        await Actions.MergeAsync(Item(Finished() with { Commit = null, Head = "h3ad" }, pr: 12, TicketState.InReview), "merge");
        Assert.Equal("h3ad", _github.MergedHead);

        // A run from before heads were recorded: the branch in the project folder is what its check and review saw.
        _localHead = "l0cal";
        await Actions.MergeAsync(Item(Finished(), pr: 13, TicketState.InReview), "merge");
        Assert.Equal("l0cal", _github.MergedHead);
    }

    [Fact]
    public async Task Without_a_known_commit_nothing_is_merged()
    {
        _localHead = null; // no head recorded, no commit, and the branch is not in the project folder any more

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Actions.MergeAsync(Item(Finished(), pr: 12, TicketState.InReview), "merge"));

        Assert.Contains("cannot tell which commit", error.Message);
        Assert.Empty(_github.Merged);
        Assert.Empty(_log.Events);
    }

    [Fact]
    public async Task A_ticket_with_a_pull_request_cannot_get_a_second_one()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Actions.OpenPullRequestAsync(Item(Finished(), pr: 3)));
    }

    [Fact]
    public async Task Merging_uses_the_chosen_method_and_records_the_merge_commit()
    {
        var item = Item(Finished() with { Commit = "c0mm1t", Head = "c0mm1t" }, pr: 12, TicketState.InReview);
        await Actions.MergeAsync(item, "merge");

        Assert.Equal((12, "merge"), _github.Merged.Single());
        Assert.Equal("c0mm1t", _github.MergedHead); // GitHub is asked to merge the commit that was judged
        var decided = Assert.IsType<TicketDecided>(_log.Events.Single());
        Assert.Equal((TicketDecision.Merged, "abc123", 12), (decided.Decision, decided.MergeCommit, decided.PullRequestNumber));
    }

    [Fact]
    public async Task Dropping_closes_the_pull_request_with_the_note()
    {
        await Actions.DropAsync(Item(Finished(), pr: 12, TicketState.InReview), "Not needed any more");

        Assert.Equal((12, "Dropped in Galley: Not needed any more"), _github.Closed.Single());
        Assert.Equal(TicketDecision.Dropped, Assert.IsType<TicketDecided>(_log.Events.Single()).Decision);
    }

    [Fact]
    public async Task Dropping_without_a_pull_request_only_records_the_decision()
    {
        await Actions.DropAsync(Item(Finished()), null);

        Assert.Empty(_github.Closed);
        Assert.Single(_log.Events);
    }

    [Theory]
    [InlineData("MERGED", TicketDecision.Merged)]
    [InlineData("CLOSED", TicketDecision.Dropped)]
    public async Task A_pull_request_merged_or_closed_on_github_is_recorded(string state, TicketDecision expected)
    {
        _github.Status = new PullRequestStatus(state, "UNKNOWN");

        await Actions.SyncAsync(Item(Finished(), pr: 12, TicketState.InReview));

        var decided = Assert.IsType<TicketDecided>(_log.Events.Single());
        Assert.Equal((expected, "github"), (decided.Decision, decided.DecidedBy));
    }

    [Fact]
    public async Task An_open_pull_request_is_only_read()
    {
        _github.Status = new PullRequestStatus("OPEN", "CONFLICTING");

        var status = await Actions.SyncAsync(Item(Finished(), pr: 12, TicketState.InReview));

        Assert.True(status!.HasConflicts);
        Assert.Empty(_log.Events);
    }

    private sealed class FakeGitHub : IPullRequests
    {
        public GitHubRepository? Repository { get; set; } = new("owner/repo", "trunk");
        public PullRequestStatus Status { get; set; } = new("OPEN", "MERGEABLE");
        public List<string> Pushed { get; } = [];
        public List<(string Branch, string Base, string Title, string Body)> Opened { get; } = [];
        public List<(int, string)> Merged { get; } = [];
        public List<(int, string)> Closed { get; } = [];

        public Task<GitHubRepository?> RepositoryAsync(string repositoryRoot) => Task.FromResult(Repository);

        public HashSet<string> GoneBranches { get; } = [];

        public Task<bool> BranchExistsAsync(string repositoryRoot, string branch) => Task.FromResult(!GoneBranches.Contains(branch));

        public Task<string> PushAsync(string repositoryRoot, string branch)
        {
            Pushed.Add(branch);
            return Task.FromResult("pushed1");
        }

        public Task<PullRequestRef> OpenAsync(string repositoryRoot, string branch, string baseBranch, string title, string body)
        {
            Opened.Add((branch, baseBranch, title, body));
            return Task.FromResult(new PullRequestRef(12, "https://github.com/owner/repo/pull/12"));
        }

        public Task<PullRequestStatus> StatusAsync(string repositoryRoot, int number) => Task.FromResult(Status);

        public string? MergedHead { get; private set; }

        public Task<string?> MergeAsync(string repositoryRoot, int number, string method, string? headCommit = null)
        {
            MergedHead = headCommit;
            Merged.Add((number, method));
            return Task.FromResult<string?>("abc123");
        }

        public Task CloseAsync(string repositoryRoot, int number, string comment)
        {
            Closed.Add((number, comment));
            return Task.CompletedTask;
        }
    }

    private sealed class ListLog : IEventLog
    {
        public List<RunEvent> Events { get; } = [];

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(@event);
            return Task.FromResult((long)Events.Count);
        }

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
