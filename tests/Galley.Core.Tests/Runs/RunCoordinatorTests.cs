using System.Runtime.CompilerServices;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Runs;

public sealed class RunCoordinatorTests
{
    private static readonly Ticket Ticket = new()
    {
        Id = "T-001",
        Title = "Add sub",
        Intent = ["sub(5, 3) returns 2"],
        Body = "## Intent\n- sub(5, 3) returns 2",
    };

    private static readonly RunSettings Settings = new() { WorkingDirectory = @"C:\project", Model = "haiku", MaxBudgetUsd = 0.5m };

    private readonly InMemoryEventLog _log = new();
    private readonly FakeWorkspaces _workspaces = new();

    private RunCoordinator Coordinator(IAgentAdapter adapter) => new(_log, adapter, _workspaces, "home");

    [Fact]
    public async Task Records_start_worktree_agent_events_commit_and_finish_in_that_order()
    {
        var adapter = new FakeAdapter(id => [
            new AgentMessage { RunId = id, Text = "working" },
            new RunFinished { RunId = id, Outcome = RunOutcome.Completed },
        ]);

        var yielded = await Coordinator(adapter).RunAsync(Ticket, Settings).ToListAsync();

        Assert.Equal(_log.Events, yielded);
        Assert.Collection(yielded.Select(s => s.Event),
            e => Assert.Equal(Environment.ProcessId, Assert.IsType<RunStarted>(e).HostProcessId),
            e => Assert.Equal("galley/x", Assert.IsType<WorktreeCreated>(e).Branch),
            e => Assert.IsType<AgentMessage>(e),
            e => Assert.Equal(3, Assert.IsType<ChangesCommitted>(e).FilesChanged),
            e => Assert.Equal(RunOutcome.Completed, Assert.IsType<RunFinished>(e).Outcome));
        Assert.Single(yielded.Select(s => s.Event.RunId).Distinct());
    }

    [Fact]
    public async Task The_agent_works_in_the_worktree_not_in_the_project()
    {
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        await Coordinator(adapter).RunAsync(Ticket, Settings with { BaseRef = "develop" }).ToListAsync();

        var request = adapter.LastRequest!;
        Assert.Equal(FakeWorkspaces.WorktreePath, request.WorkingDirectory);
        Assert.Equal((@"C:\project", "develop"), _workspaces.CreatedFrom);
        Assert.StartsWith("T-001-", request.RunId);
        Assert.Contains("sub(5, 3) returns 2", request.Prompt);
        Assert.Contains("Do not commit", request.Prompt);
        Assert.Equal(0.5m, request.MaxBudgetUsd);
        Assert.Equal(Path.Combine("home", "runs", request.RunId, "native.ndjson"), request.NativeLogPath);
    }

    [Fact]
    public async Task Commit_message_names_the_ticket_run_and_outcome()
    {
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Stopped }]);

        await Coordinator(adapter).RunAsync(Ticket, Settings).ToListAsync();

        Assert.StartsWith("T-001: Add sub\n\nGalley-Run: T-001-", _workspaces.CommitMessage);
        Assert.EndsWith("Galley-Outcome: stopped", _workspaces.CommitMessage);
    }

    [Fact]
    public async Task Changes_of_a_stopped_run_are_committed_and_recorded_even_after_cancellation()
    {
        using var stop = new CancellationTokenSource();
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Stopped }], beforeEvents: stop.Cancel);

        await Coordinator(adapter).RunAsync(Ticket, Settings, stop.Token).ToListAsync();

        Assert.Contains(_log.Events, s => s.Event is ChangesCommitted);
        Assert.Equal(RunOutcome.Stopped, Assert.IsType<RunFinished>(_log.Events.Last().Event).Outcome);
    }

    [Fact]
    public async Task No_changes_means_no_commit_event()
    {
        _workspaces.NextCommit = null;
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        await Coordinator(adapter).RunAsync(Ticket, Settings).ToListAsync();

        Assert.DoesNotContain(_log.Events, s => s.Event is ChangesCommitted);
        Assert.Equal(RunOutcome.Completed, Assert.IsType<RunFinished>(_log.Events.Last().Event).Outcome);
    }

    [Fact]
    public async Task A_failed_commit_turns_a_completed_run_into_a_failed_one()
    {
        _workspaces.CommitError = "pre-commit hook rejected";
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        await Coordinator(adapter).RunAsync(Ticket, Settings).ToListAsync();

        var finished = Assert.IsType<RunFinished>(_log.Events.Last().Event);
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Contains("pre-commit hook rejected", finished.Error);
    }

    [Fact]
    public async Task Without_a_worktree_the_agent_is_not_started()
    {
        _workspaces.CreateError = "Not a git repository: C:\\project";
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        var events = (await Coordinator(adapter).RunAsync(Ticket, Settings).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Null(adapter.LastRequest);
        Assert.Collection(events,
            e => Assert.IsType<RunStarted>(e),
            e => Assert.Contains("Not a git repository", Assert.IsType<RunFinished>(e).Error));
    }

    [Fact]
    public async Task An_agent_that_ends_without_a_result_finishes_the_run_as_failed()
    {
        var adapter = new FakeAdapter(id => [new AgentMessage { RunId = id, Text = "bye" }]);

        await Coordinator(adapter).RunAsync(Ticket, Settings).ToListAsync();

        Assert.Equal(RunOutcome.Failed, Assert.IsType<RunFinished>(_log.Events.Last().Event).Outcome);
    }

    [Fact]
    public async Task A_stop_request_in_the_log_stops_the_agent_and_the_run_ends_committed_and_stopped()
    {
        var coordinator = new RunCoordinator(_log, new UntilCancelledAdapter(), _workspaces, "home", TimeSpan.FromMilliseconds(10));

        var events = new List<RunEvent>();
        await foreach (var stored in coordinator.RunAsync(Ticket, Settings).WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token))
        {
            events.Add(stored.Event);
            if (stored.Event is AgentMessage)
            {
                await _log.AppendAsync(new StopRequested { RunId = stored.Event.RunId, RequestedBy = "desktop" });
            }
        }

        Assert.Contains(events, e => e is ChangesCommitted);
        Assert.Equal(RunOutcome.Stopped, Assert.IsType<RunFinished>(events.Last()).Outcome);
    }

    [Fact]
    public async Task A_stop_request_for_another_run_is_ignored()
    {
        var coordinator = new RunCoordinator(_log, new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]), _workspaces, "home", TimeSpan.FromMilliseconds(10));
        await _log.AppendAsync(new StopRequested { RunId = "someone-else", RequestedBy = "desktop" });

        var events = await coordinator.RunAsync(Ticket, Settings).ToListAsync();

        Assert.Equal(RunOutcome.Completed, Assert.IsType<RunFinished>(events.Last().Event).Outcome);
    }

    private static ContinueRun Round2(string path, bool mergeBase = false, bool push = false) => new()
    {
        PreviousRunId = "T-001-prev",
        Workspace = new RunWorkspace(@"C:\project", path, "galley/T-001-prev", "HEAD", "base000", "main"),
        Round = 2,
        Note = "Also handle negative numbers.",
        MergeBaseBranch = mergeBase,
        PushWhenDone = push,
    };

    [Fact]
    public async Task A_round_in_which_galley_commits_nothing_still_records_where_the_branch_stands_and_pushes_a_clean_base_merge()
    {
        var existing = Directory.CreateTempSubdirectory("galley-round").FullName;
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);
        var pushes = new FakePullRequests();
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home", pullRequests: pushes);

        // The base merges cleanly (git makes that commit itself) and the agent changes nothing: Galley has nothing to commit.
        _workspaces.NextCommit = null;
        _workspaces.Head = "before1";
        _workspaces.HeadAfterBaseMerge = "merged2";
        var events = (await coordinator.RunAsync(Ticket, Settings with { Continue = Round2(existing, mergeBase: true, push: true) }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.DoesNotContain(events, e => e is ChangesCommitted);
        Assert.Equal("merged2", Assert.Single(events.OfType<BranchHeadRecorded>()).Commit); // what the check and the review saw
        Assert.Equal(["galley/T-001-prev"], pushes.Pushed); // the pull request gets the merge of the base
        Assert.Single(events.OfType<BranchPushed>());

        // The run's summary carries it, so a merge can be held to it.
        var projection = new RunsProjection();
        long sequence = 0;
        foreach (var e in events)
        {
            projection.Apply(new StoredEvent(++sequence, e));
        }

        var run = projection.Runs.Single();
        Assert.Equal((null, "merged2"), (run.Commit, run.Head));

        // A round that moves nothing (no base merge, nothing changed) records the head too and pushes nothing new.
        pushes.Pushed.Clear();
        _workspaces.HeadAfterBaseMerge = null;
        var quiet = (await coordinator.RunAsync(Ticket, Settings with { Continue = Round2(existing, push: true) }).ToListAsync()).Select(s => s.Event).ToList();
        Assert.Equal("merged2", Assert.Single(quiet.OfType<BranchHeadRecorded>()).Commit);
        Assert.Empty(pushes.Pushed);
    }

    [Fact]
    public async Task A_later_round_continues_in_the_same_worktree_with_the_owners_note()
    {
        var existing = Directory.CreateTempSubdirectory("galley-round").FullName;
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);
        var pushes = new FakePullRequests();
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home", pullRequests: pushes);

        var events = (await coordinator.RunAsync(Ticket, Settings with { Continue = Round2(existing) }).ToListAsync()).Select(s => s.Event).ToList();

        var started = Assert.IsType<RunStarted>(events[0]);
        Assert.Equal((2, "T-001-prev"), (started.Round, started.ContinuesRunId));
        Assert.True(Assert.IsType<WorktreeCreated>(events[1]).Reused);
        Assert.Null(_workspaces.CreatedFrom); // no new worktree
        Assert.Equal(existing, adapter.LastRequest!.WorkingDirectory);
        Assert.Contains("round 2", adapter.LastRequest.Prompt);
        Assert.Contains("Also handle negative numbers.", adapter.LastRequest.Prompt);
        Assert.Contains("(round 2)", _workspaces.CommitMessage);
        Assert.Empty(pushes.Pushed); // no pull request yet: nothing is pushed
    }

    [Fact]
    public async Task A_round_on_a_branch_with_a_pull_request_pushes_its_commit()
    {
        var existing = Directory.CreateTempSubdirectory("galley-round").FullName;
        var pushes = new FakePullRequests();
        var coordinator = new RunCoordinator(_log, new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]), _workspaces, "home", pullRequests: pushes);

        var events = (await coordinator.RunAsync(Ticket, Settings with { Continue = Round2(existing, push: true) }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Equal(["galley/T-001-prev"], pushes.Pushed);
        Assert.Contains(events, e => e is BranchPushed);
        Assert.IsType<RunFinished>(events.Last());
    }

    [Fact]
    public async Task Merging_the_base_branch_hands_conflicts_to_the_agent()
    {
        var existing = Directory.CreateTempSubdirectory("galley-round").FullName;
        _workspaces.NextConflicts = ["calc.py"];
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        var events = (await Coordinator(adapter).RunAsync(Ticket, Settings with { Continue = Round2(existing, mergeBase: true) }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Equal(["main"], _workspaces.MergedBaseBranches);
        Assert.Equal(["calc.py"], Assert.Single(events.OfType<BaseBranchMerged>()).Conflicts);
        Assert.Contains("merge conflicts", adapter.LastRequest!.Prompt);
        Assert.Contains("- calc.py", adapter.LastRequest.Prompt);
    }

    [Fact]
    public async Task A_round_whose_worktree_is_gone_fails_without_starting_the_agent()
    {
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        var events = (await Coordinator(adapter).RunAsync(Ticket, Settings with { Continue = Round2(@"C:\no\such\worktree") }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Null(adapter.LastRequest);
        Assert.Contains("is gone", Assert.IsType<RunFinished>(events.Last()).Error);
    }

    [Fact]
    public void Prompt_asks_for_an_intent_report_only_when_there_is_intent()
    {
        Assert.Contains("Intent line", RunCoordinator.BuildPrompt(Ticket));
        Assert.DoesNotContain("Intent line", RunCoordinator.BuildPrompt(Ticket with { Intent = [], Body = "Tidy up." }));
    }

    // ── Check and review ──────────────────────────────────────────────────────

    private const string ReviewJson = """
        {"intent":[{"line":1,"status":"met","reason":"sub is in calc.py"}],"findings":["No test for negatives."],"summary":"Fine."}
        """;

    private static FakeAdapter AuthorAndReviewer(decimal authorCost = 0.10m, string reviewAnswer = ReviewJson) => new(
        id => [
            new UsageReported { RunId = id, CostUsd = authorCost },
            new RunFinished { RunId = id, Outcome = RunOutcome.Completed },
        ],
        review: id => [
            new AgentSessionStarted { RunId = id, SessionId = "s", Model = "claude-sonnet-x" },
            new AgentMessage { RunId = id, Text = "looking" },
            new UsageReported { RunId = id, CostUsd = 0.03m },
            new RunFinished { RunId = id, Outcome = RunOutcome.Completed, Summary = reviewAnswer },
        ]);

    [Fact]
    public async Task A_completed_run_is_checked_then_reviewed_before_it_finishes()
    {
        var checks = new FakeChecks(passed: false);
        var adapter = AuthorAndReviewer();
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home", checks: checks);

        var events = (await coordinator.RunAsync(Ticket, Settings with { Check = "dotnet test", ReviewModel = "sonnet" }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Equal(("dotnet test", FakeWorkspaces.WorktreePath), checks.Ran);
        Assert.Contains("Galley runs the project's check `dotnet test`", adapter.Requests[0].Prompt);
        var types = events.Select(e => e.GetType().Name).ToList();
        Assert.Equal(["ChangesCommitted", "CheckFinished", "ReviewFinished", "RunFinished"], types.Skip(types.IndexOf("ChangesCommitted")));
        Assert.DoesNotContain(events, e => e is AgentMessage { Text: "looking" }); // the reviewer's chatter is not recorded

        var review = Assert.Single(events.OfType<ReviewFinished>());
        Assert.Equal(("claude-sonnet-x", 0.03m), (review.Model, review.CostUsd));
        Assert.Equal(IntentStatus.Met, Assert.Single(review.Intent).Status);
        Assert.Equal(["No test for negatives."], review.Findings);
        Assert.Contains("FAILED", adapter.Requests[1].Prompt); // the reviewer knows the check failed
    }

    [Fact]
    public async Task A_run_without_a_budget_limits_neither_the_agent_nor_the_reviewer_and_holds_nothing()
    {
        var adapter = AuthorAndReviewer(authorCost: 7m);

        var events = await Coordinator(adapter).RunAsync(Ticket, Settings with { MaxBudgetUsd = null, ReviewModel = "sonnet" }).ToListAsync();

        Assert.Null(adapter.Requests[0].MaxBudgetUsd);
        Assert.Null(adapter.Requests[1].MaxBudgetUsd);
        Assert.Null(events.Select(e => e.Event).OfType<RunStarted>().Single().BudgetUsd);
        Assert.Null(events.Select(e => e.Event).OfType<ReviewFinished>().Single().Error); // not skipped for lack of budget
    }

    [Fact]
    public async Task The_reviewer_of_a_later_round_is_told_what_the_earlier_reviews_said_and_what_the_round_changed()
    {
        var existing = Directory.CreateTempSubdirectory("galley-round").FullName;
        var adapter = AuthorAndReviewer(authorCost: 0.20m);
        var before = new ReviewFinished { RunId = "r1", Agent = "fake", Findings = ["sub ignores negative numbers"], Notes = ["rename tmp"] };

        await Coordinator(adapter).RunAsync(Ticket, Settings with
        {
            ReviewModel = "sonnet",
            Continue = Round2(existing) with
            {
                EarlierReviews = [before], PreviousCommit = "abc123",
                PreviousReview = before with { Findings = ["sub ignores negative numbers", "a finding the owner dismissed"] },
                DismissedFindings = ["a finding the owner dismissed"],
            },
        }).ToListAsync();

        var author = adapter.Requests[0].Prompt;
        Assert.Contains("- sub ignores negative numbers", author);
        Assert.DoesNotContain("the owner dismissed", author); // the agent is not asked to fix what the owner dismissed
        Assert.Contains("nothing else", author);

        var review = adapter.Requests[1].Prompt;
        Assert.Contains("This is round 2 of the ticket.", review);
        Assert.Contains("1. sub ignores negative numbers", review);
        Assert.Contains("- rename tmp", review);
        Assert.Contains("+changed since abc123", review);
        Assert.Contains("+def sub", review); // the whole change is still there
    }

    [Fact]
    public async Task The_reviewer_is_read_only_answers_in_json_and_spends_only_what_is_left_of_the_budget()
    {
        var adapter = AuthorAndReviewer(authorCost: 0.20m);

        await Coordinator(adapter).RunAsync(Ticket, Settings with { ReviewModel = "sonnet" }).ToListAsync();

        var review = adapter.Requests[1];
        Assert.True(review.ReadOnly);
        Assert.Equal(IntentReview.Schema, review.OutputSchema);
        Assert.Equal("sonnet", review.Model);
        Assert.Equal(0.30m, review.MaxBudgetUsd);
        Assert.Equal(FakeWorkspaces.WorktreePath, review.WorkingDirectory);
        Assert.Contains("+def sub", review.Prompt);
        Assert.Contains("1. sub(5, 3) returns 2", review.Prompt);
        Assert.Equal(Path.Combine("home", "runs", review.RunId, "review.ndjson"), review.NativeLogPath);
    }

    [Fact]
    public async Task No_review_when_the_budget_is_used_up_and_the_reason_is_recorded()
    {
        var adapter = AuthorAndReviewer(authorCost: 0.48m);

        var events = (await Coordinator(adapter).RunAsync(Ticket, Settings with { ReviewModel = "sonnet" }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Single(adapter.Requests);
        Assert.Contains("Skipped", Assert.Single(events.OfType<ReviewFinished>()).Error);
    }

    [Fact]
    public async Task An_unreadable_review_answer_is_recorded_as_an_error()
    {
        var adapter = AuthorAndReviewer(reviewAnswer: "I think it is fine");

        var events = (await Coordinator(adapter).RunAsync(Ticket, Settings with { ReviewModel = "sonnet" }).ToListAsync()).Select(s => s.Event).ToList();

        var review = Assert.Single(events.OfType<ReviewFinished>());
        Assert.NotNull(review.Error);
        Assert.Equal(0.03m, review.CostUsd);
    }

    [Fact]
    public async Task Nothing_changed_means_nothing_to_review()
    {
        _workspaces.Diff = "";
        var adapter = AuthorAndReviewer();

        var events = (await Coordinator(adapter).RunAsync(Ticket, Settings with { ReviewModel = "sonnet" }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Single(adapter.Requests);
        Assert.DoesNotContain(events, e => e is ReviewFinished);
    }

    [Theory]
    [InlineData(RunOutcome.Failed)]
    [InlineData(RunOutcome.Stopped)]
    public async Task Unfinished_work_is_neither_checked_nor_reviewed(RunOutcome outcome)
    {
        var checks = new FakeChecks(passed: true);
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = outcome }]);
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home", checks: checks);

        var events = (await coordinator.RunAsync(Ticket, Settings with { Check = "dotnet test", ReviewModel = "sonnet" }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Null(checks.Ran);
        Assert.Single(adapter.Requests);
        Assert.DoesNotContain(events, e => e is CheckFinished or ReviewFinished);
    }

    [Fact]
    public async Task The_reviewer_can_be_another_agent()
    {
        var author = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);
        var reviewer = AuthorAndReviewer();
        var coordinator = new RunCoordinator(_log, author, _workspaces, "home", reviewer: reviewer);

        var events = (await coordinator.RunAsync(Ticket, Settings with { ReviewModel = "opus" }).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Single(author.Requests);
        Assert.True(Assert.Single(reviewer.Requests).ReadOnly);
        Assert.Equal("fake", Assert.Single(events.OfType<ReviewFinished>()).Agent);
        Assert.Equal("fake", Assert.IsType<RunStarted>(events[0]).Agent);
    }

    [Fact]
    public async Task When_the_pause_check_gives_a_reason_the_agent_is_stopped_its_work_committed_and_the_run_paused()
    {
        var coordinator = new RunCoordinator(_log, new UntilCancelledAdapter(), _workspaces, "home", TimeSpan.FromMilliseconds(10));
        var asked = 0;

        var events = (await coordinator.RunAsync(Ticket, Settings with
            {
                ReviewModel = "opus",
                PauseCheck = _ => Task.FromResult(++asked < 3 ? null : "the daily budget was lowered to $1.00."),
            })
            .ToListAsync()).Select(s => s.Event).ToList();

        Assert.Contains(events, e => e is ChangesCommitted);
        Assert.DoesNotContain(events, e => e is ReviewFinished);
        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal((RunOutcome.Stopped, PauseReasons.DailyBudget), (finished.Outcome, finished.Paused)); // the owner's limit, not a failure
        Assert.Equal("Paused: the daily budget was lowered to $1.00. The work so far is committed.", finished.Error);
        Assert.Equal(3, asked);
    }

    [Fact]
    public async Task A_pause_check_that_fails_now_and_then_keeps_watching_and_never_fails_the_run()
    {
        var coordinator = new RunCoordinator(_log, new UntilCancelledAdapter(), _workspaces, "home", TimeSpan.FromMilliseconds(10));
        var asked = 0;

        // The settings cannot be read twice (saved half-way, edited into invalid JSON), then the lowered budget is seen.
        var events = (await coordinator.RunAsync(Ticket, Settings with
            {
                PauseCheck = _ => ++asked switch
                {
                    1 => throw new IOException("projects.json is in use"),
                    2 => throw new InvalidOperationException("unexpected"),
                    _ => Task.FromResult<string?>("the daily budget was lowered to $1.00."),
                },
            })
            .ToListAsync()).Select(s => s.Event).ToList();

        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal((RunOutcome.Stopped, PauseReasons.DailyBudget), (finished.Outcome, finished.Paused)); // still paused by the limit, not failed by the watcher
        Assert.Equal(3, asked);
    }

    [Fact]
    public async Task At_the_time_limit_the_agent_is_stopped_its_work_committed_and_the_run_paused()
    {
        var coordinator = new RunCoordinator(_log, new UntilCancelledAdapter(), _workspaces, "home", TimeSpan.FromMilliseconds(10));

        var events = (await coordinator.RunAsync(Ticket, Settings with { TimeLimit = TimeSpan.FromMilliseconds(200), ReviewModel = "opus" })
            .ToListAsync()).Select(s => s.Event).ToList();

        Assert.Contains(events, e => e is ChangesCommitted);
        Assert.DoesNotContain(events, e => e is ReviewFinished);
        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal((RunOutcome.Stopped, PauseReasons.TimeLimit), (finished.Outcome, finished.Paused)); // a limit, not a failure
        Assert.Contains("time limit", finished.Error);
    }

    [Theory]
    [InlineData(false, PauseReasons.RunBudget, "the run's budget ($0.50)")]
    [InlineData(true, PauseReasons.DailyBudget, "today's budget ($0.50)")]
    public async Task A_run_that_used_up_its_budget_is_paused_with_its_work_committed_not_failed(bool openBudget, string reason, string named)
    {
        var checks = new FakeChecks(passed: true);
        var adapter = new FakeAdapter(id =>
        [
            new UsageReported { RunId = id, CostUsd = 0.5m },
            new RunFinished { RunId = id, Outcome = RunOutcome.Failed, Error = "error_max_budget_usd", Paused = PauseReasons.Budget },
        ]);
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home", checks: checks);

        var events = (await coordinator.RunAsync(Ticket, Settings with { OpenBudget = openBudget, Check = "dotnet test", ReviewModel = "sonnet" })
            .ToListAsync()).Select(s => s.Event).ToList();

        Assert.Contains(events, e => e is ChangesCommitted);
        Assert.DoesNotContain(events, e => e is CheckFinished or ReviewFinished); // unfinished work is not judged
        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal((RunOutcome.Stopped, reason), (finished.Outcome, finished.Paused));
        Assert.Contains(named, finished.Error);
    }

    [Fact]
    public async Task Resuming_a_paused_run_goes_on_in_the_same_round_and_the_agents_own_session()
    {
        var existing = Directory.CreateTempSubdirectory("galley-resume").FullName;
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home");
        var resume = Round2(existing) with { Round = 1, Note = null, Resume = true, SessionId = "session-7" };

        var events = (await coordinator.RunAsync(Ticket, Settings with { Continue = resume }).ToListAsync()).Select(s => s.Event).ToList();

        var started = Assert.IsType<RunStarted>(events[0]);
        Assert.Equal((1, "T-001-prev"), (started.Round, started.ContinuesRunId));
        Assert.Equal("session-7", adapter.LastRequest!.ResumeSessionId);
        Assert.Equal(existing, adapter.LastRequest.WorkingDirectory);
        Assert.Contains("paused by a limit", adapter.LastRequest.Prompt);
        Assert.DoesNotContain("sent it back", adapter.LastRequest.Prompt); // nobody judged it: it is not a new round
    }

    [Fact]
    public async Task A_new_round_starts_a_session_of_its_own()
    {
        var existing = Directory.CreateTempSubdirectory("galley-round").FullName;
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        await new RunCoordinator(_log, adapter, _workspaces, "home").RunAsync(Ticket, Settings with { Continue = Round2(existing) with { SessionId = "session-7" } }).ToListAsync();

        Assert.Null(adapter.LastRequest!.ResumeSessionId);
    }

    [Fact]
    public async Task An_unexpected_failure_still_commits_the_work_and_ends_the_run_as_failed()
    {
        var adapter = new FakeAdapter(id => [new AgentMessage { RunId = id, Text = "working" }], beforeEvents: () => throw new IOException("the disk is full"));
        var coordinator = new RunCoordinator(_log, adapter, _workspaces, "home");

        var events = (await coordinator.RunAsync(Ticket, Settings).ToListAsync()).Select(s => s.Event).ToList(); // nothing escapes

        Assert.Contains(events, e => e is ChangesCommitted); // what the agent did so far is not lost
        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Contains("the disk is full", finished.Error);
    }

    [Fact]
    public async Task The_time_limit_is_for_the_agent_and_does_not_cut_the_check_or_the_review()
    {
        var checks = new SlowChecks(async cancel => await Task.Delay(2500, cancel)); // well past the limit
        var coordinator = new RunCoordinator(_log, AuthorAndReviewer(), _workspaces, "home", TimeSpan.FromMilliseconds(10), checks: checks);

        var events = (await coordinator.RunAsync(Ticket, Settings with { TimeLimit = TimeSpan.FromMilliseconds(1500), Check = "dotnet test", ReviewModel = "sonnet" })
            .ToListAsync()).Select(s => s.Event).ToList();

        Assert.True(Assert.Single(events.OfType<CheckFinished>()).Passed);
        Assert.Single(events.OfType<ReviewFinished>());
        Assert.Equal(RunOutcome.Completed, Assert.IsType<RunFinished>(events.Last()).Outcome);
    }

    [Fact]
    public async Task A_stop_during_the_check_leaves_a_failed_check_and_a_stopped_run_never_a_clean_result()
    {
        string? runId = null;
        var checks = new SlowChecks(async cancel =>
        {
            await _log.AppendAsync(new StopRequested { RunId = runId!, RequestedBy = "desktop" });
            await Task.Delay(TimeSpan.FromSeconds(10), cancel);
        });
        var coordinator = new RunCoordinator(_log, AuthorAndReviewer(), _workspaces, "home", TimeSpan.FromMilliseconds(10), checks: checks);

        var events = new List<RunEvent>();
        await foreach (var stored in coordinator.RunAsync(Ticket, Settings with { Check = "dotnet test", ReviewModel = "sonnet" }))
        {
            runId = stored.Event.RunId;
            events.Add(stored.Event);
        }

        var check = Assert.Single(events.OfType<CheckFinished>());
        Assert.False(check.Passed);
        Assert.Contains("interrupted", check.Output);
        Assert.DoesNotContain(events, e => e is ReviewFinished);
        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal(RunOutcome.Stopped, finished.Outcome);
        Assert.Contains("not checked", finished.Error);
    }

    [Fact]
    public void A_later_round_hears_about_the_failed_check_and_the_reviewers_objections()
    {
        var resume = Round2(@"C:\wt") with
        {
            PreviousCheck = new CheckFinished { RunId = "p", Command = "pytest", Passed = false, ExitCode = 1, Output = "FAILED test_sub" },
            PreviousReview = new ReviewFinished
            {
                RunId = "p", Agent = "claude-code",
                Intent = [
                    new IntentVerdict { Line = "sub(5, 3) returns 2", Status = IntentStatus.Partly, Reason = "Returns 2.0." },
                    new IntentVerdict { Line = "fine line", Status = IntentStatus.Met, Reason = "ok" },
                ],
                Findings = ["calc.pyc was committed."],
            },
        };

        var prompt = RunCoordinator.BuildPrompt(Ticket, resume);

        Assert.Contains("`pytest` failed", prompt);
        Assert.Contains("FAILED test_sub", prompt);
        Assert.Contains("Intent \"sub(5, 3) returns 2\": partly. Returns 2.0.", prompt);
        Assert.DoesNotContain("fine line", prompt);
        Assert.Contains("- calc.pyc was committed.", prompt);
    }

    /// <summary>A check that takes a while and passes, unless it is cancelled first (then it throws, as a killed process would).</summary>
    private sealed class SlowChecks(Func<CancellationToken, Task> work) : ICheckRunner
    {
        public async Task<CheckFinished> RunAsync(string runId, string command, string workingDirectory, CancellationToken cancellationToken = default)
        {
            await work(cancellationToken);
            return new CheckFinished { RunId = runId, Command = command, Passed = true, ExitCode = 0, Output = "ok" };
        }
    }

    private sealed class FakeChecks(bool passed) : ICheckRunner
    {
        public (string Command, string Directory)? Ran { get; private set; }

        public Task<CheckFinished> RunAsync(string runId, string command, string workingDirectory, CancellationToken cancellationToken = default)
        {
            Ran = (command, workingDirectory);
            return Task.FromResult(new CheckFinished { RunId = runId, Command = command, Passed = passed, ExitCode = passed ? 0 : 1, Output = "1 failed" });
        }
    }

    private sealed class FakeAdapter(Func<string, RunEvent[]> events, Action? beforeEvents = null, Func<string, RunEvent[]>? review = null) : IAgentAdapter
    {
        public List<AgentRunRequest> Requests { get; } = [];
        public AgentRunRequest? LastRequest => Requests.LastOrDefault();
        public string Name => "fake";

        public async IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            beforeEvents?.Invoke();
            foreach (var e in (request.ReadOnly && review is not null ? review : events)(request.RunId))
            {
                await Task.Yield();
                yield return e;
            }
        }
    }

    /// <summary>Works until cancelled, then reports the run as stopped (like the real adapter).</summary>
    private sealed class UntilCancelledAdapter : IAgentAdapter
    {
        public string Name => "slow";

        public async IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new AgentMessage { RunId = request.RunId, Text = "working" };
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            yield return new RunFinished { RunId = request.RunId, Outcome = RunOutcome.Stopped };
        }
    }

    private sealed class FakePullRequests : IPullRequests
    {
        public List<string> Pushed { get; } = [];

        public Task<string> PushAsync(string repositoryRoot, string branch)
        {
            Pushed.Add(branch);
            return Task.FromResult("pushed123");
        }

        public Task<GitHubRepository?> RepositoryAsync(string repositoryRoot) => throw new NotSupportedException();
        public Task<PullRequestRef> OpenAsync(string repositoryRoot, string branch, string baseBranch, string title, string body) => throw new NotSupportedException();
        public Task<PullRequestStatus> StatusAsync(string repositoryRoot, int number) => throw new NotSupportedException();
        public Task<string?> MergeAsync(string repositoryRoot, int number, string method, string? headCommit = null) => throw new NotSupportedException();
        public Task CloseAsync(string repositoryRoot, int number, string comment) => throw new NotSupportedException();
    }

    private sealed class FakeWorkspaces : IRunWorkspaces
    {
        public const string WorktreePath = @"C:\galley\worktrees\project\run";

        public (string Repo, string? BaseRef)? CreatedFrom { get; private set; }
        public string? CommitMessage { get; private set; }
        public string? CreateError { get; set; }
        public string? CommitError { get; set; }
        public CommitInfo? NextCommit { get; set; } = new("abc123def456", 3, 10, 2);

        public Task<RunWorkspace> CreateAsync(string runId, string repositoryPath, string? baseRef, CancellationToken cancellationToken = default)
        {
            if (CreateError is not null)
            {
                throw new GitException(CreateError);
            }

            CreatedFrom = (repositoryPath, baseRef);
            return Task.FromResult(new RunWorkspace(repositoryPath, WorktreePath, "galley/x", baseRef ?? "HEAD", "base000"));
        }

        public Task<CommitInfo?> CommitAllAsync(RunWorkspace workspace, string message, CancellationToken cancellationToken = default)
        {
            CommitMessage = message;
            return CommitError is not null ? throw new GitException(CommitError) : Task.FromResult(NextCommit);
        }

        public string Diff { get; set; } = "diff --git a/calc.py b/calc.py\n+def sub(a, b):";

        public Task<string> DiffAsync(RunWorkspace workspace, CancellationToken cancellationToken = default) => Task.FromResult(Diff);

        public Task<string> DiffSinceAsync(RunWorkspace workspace, string commit, CancellationToken cancellationToken = default) => Task.FromResult($"+changed since {commit}");

        public List<string> MergedBaseBranches { get; } = [];
        public IReadOnlyList<string> NextConflicts { get; set; } = [];

        /// <summary>Where the branch stands; a merge of the base moves it to <see cref="HeadAfterBaseMerge"/> when that is set.</summary>
        public string? Head { get; set; }
        public string? HeadAfterBaseMerge { get; set; }

        public Task<string?> HeadAsync(RunWorkspace workspace) => Task.FromResult(Head);

        public Task<IReadOnlyList<string>> MergeBaseBranchAsync(RunWorkspace workspace, string baseBranch, CancellationToken cancellationToken = default)
        {
            MergedBaseBranches.Add(baseBranch);
            Head = HeadAfterBaseMerge ?? Head;
            return Task.FromResult(NextConflicts);
        }
    }

    private sealed class InMemoryEventLog : IEventLog
    {
        public List<StoredEvent> Events { get; } = [];

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            lock (Events)
            {
                Events.Add(new StoredEvent(Events.Count + 1, @event));
                return Task.FromResult((long)Events.Count);
            }
        }

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default)
        {
            lock (Events)
            {
                return Events.Where(e => e.Event.RunId == runId && e.Sequence > afterSequence).ToList().ToAsyncEnumerable();
            }
        }

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default)
        {
            lock (Events)
            {
                return Events.Where(e => e.Sequence > afterSequence).ToList().ToAsyncEnumerable();
            }
        }
    }
}
