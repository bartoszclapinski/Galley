using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Runs;

public sealed class RunsProjectionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private long _sequence;

    private StoredEvent S(RunEvent e) => new(++_sequence, e);

    private static RunStarted Started(string runId) => new()
    {
        RunId = runId, OccurredAt = T0, TicketId = "T-1", TicketTitle = "Title", Agent = "claude-code",
        Model = "haiku", WorkingDirectory = @"C:\repo",
    };

    [Fact]
    public void Money_counts_on_the_day_it_was_spent_not_on_the_day_its_run_started()
    {
        // Started late on the 20th, finished after midnight, reviewed again two days later.
        var projection = new RunsProjection();
        projection.Apply(S(Started("r1") with { OccurredAt = T0.AddHours(11.9) }));
        projection.Apply(S(new UsageReported { RunId = "r1", OccurredAt = T0.AddHours(12.5), CostUsd = 2m }));
        projection.Apply(S(new ReviewFinished { RunId = "r1", OccurredAt = T0.AddHours(12.6), Agent = "claude-code", CostUsd = 0.5m }));
        projection.Apply(S(new RunFinished { RunId = "r1", OccurredAt = T0.AddHours(12.6), Outcome = RunOutcome.Completed }));
        projection.Apply(S(new ReviewFinished { RunId = "r1", OccurredAt = T0.AddDays(2).AddHours(3), Agent = "claude-code", CostUsd = 1m }));

        var run = projection.Find("r1")!;
        Assert.Equal(3.5m, run.CostUsd); // the run's total is what it was
        Assert.Equal([2m, 0.5m, 1m], run.Spending.Select(s => s.Usd));

        decimal On(int day, int hour) => CostSummary.Of(projection.Runs, new DateTimeOffset(2026, 11, day, hour, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc).TodayUsd;
        Assert.Equal(0m, On(20, 23));    // nothing was reported on the day it started
        Assert.Equal(2.5m, On(21, 9));   // the agent's cost and the first review
        Assert.Equal(1m, On(22, 20));    // the review done again counts on its own day: it cannot be spent twice

        // A log from before amounts were dated: the whole cost on the day the run started, as it was.
        Assert.Equal(4m, CostSummary.Of([run with { Spending = [], CostUsd = 4m }], T0.AddHours(11.95), TimeZoneInfo.Utc).TodayUsd);
    }

    [Fact]
    public void A_run_that_ended_without_reporting_its_cost_counts_its_whole_budget_as_an_estimate()
    {
        var projection = new RunsProjection();
        var day = T0.AddHours(2);
        bool Alive(RunSummary r) => r.RunId == "live";
        void Run(string id, decimal? budget, bool agentStarted, bool finished, decimal? reported = null, string agent = "claude-code")
        {
            projection.Apply(S(Started(id) with { BudgetUsd = budget, Agent = agent }));
            if (agentStarted)
            {
                projection.Apply(S(new AgentSessionStarted { RunId = id, OccurredAt = T0.AddMinutes(1), SessionId = "s-" + id }));
            }

            if (reported is not null)
            {
                projection.Apply(S(new UsageReported { RunId = id, OccurredAt = T0.AddMinutes(5), CostUsd = reported }));
            }

            if (finished)
            {
                projection.Apply(S(new RunFinished { RunId = id, OccurredAt = T0.AddMinutes(10), Outcome = RunOutcome.Failed, Error = "killed" }));
            }
        }

        Run("killed", 3m, agentStarted: true, finished: true);             // killed after the grace period: counted as $3
        Run("gone", 2m, agentStarted: true, finished: false);              // its Galley process is gone: counted as $2
        Run("live", 5m, agentStarted: true, finished: false);              // still working: held by the daily budget, not spent
        Run("reported", 4m, agentStarted: true, finished: true, reported: 0.7m);
        Run("setup", 6m, agentStarted: false, finished: true);             // ended before the agent started: cost nothing
        Run("open", null, agentStarted: true, finished: true);             // no amount of its own: unknown, not guessed
        Run("cursor", 8m, agentStarted: true, finished: true, agent: "cursor"); // billed by its plan

        Assert.Equal(3m, projection.Find("killed")!.EstimatedCostUsd(Alive));
        Assert.Equal(2m, projection.Find("gone")!.EstimatedCostUsd(Alive));
        Assert.Null(projection.Find("live")!.EstimatedCostUsd(Alive));
        Assert.Null(projection.Find("reported")!.EstimatedCostUsd(Alive));
        Assert.Null(projection.Find("setup")!.EstimatedCostUsd(Alive));
        Assert.Null(projection.Find("open")!.EstimatedCostUsd(Alive));
        Assert.True(projection.Find("open")!.CostUnknown(Alive));
        Assert.Null(projection.Find("cursor")!.EstimatedCostUsd(Alive));

        var today = CostSummary.Of(projection.Runs, day, TimeZoneInfo.Utc, isHostAlive: Alive);
        Assert.Equal(5.7m, today.TodayUsd);
        Assert.Equal(5m, today.EstimatedTodayUsd);
        Assert.Equal((5.7m, 5m), DailyBudget.Today(projection.Runs, [], day, TimeZoneInfo.Utc, Alive)); // spent, and held by the live run
    }

    [Fact]
    public void A_started_run_is_running_until_it_finishes()
    {
        var projection = new RunsProjection();
        projection.Apply(S(Started("r1")));

        var run = projection.Find("r1")!;
        Assert.Equal(RunStatus.Running, run.Status);
        Assert.Equal("T-1", run.TicketId);
        Assert.Equal(T0, run.StartedAt);
        Assert.Null(run.FinishedAt);
    }

    [Fact]
    public void Summary_accumulates_tool_calls_usage_and_outcome()
    {
        var projection = new RunsProjection();
        projection.Apply(S(Started("r1")));
        projection.Apply(S(new AgentSessionStarted { RunId = "r1", SessionId = "s", Model = "claude-haiku-5-5" }));
        projection.Apply(S(new ToolCall { RunId = "r1", ToolCallId = "a", ToolName = "Read", InputJson = "{}" }));
        projection.Apply(S(new ToolCall { RunId = "r1", ToolCallId = "b", ToolName = "Edit", InputJson = "{}" }));
        projection.Apply(S(new UsageReported { RunId = "r1", Turns = 4, CostUsd = 0.01m }));
        var finishedAt = T0.AddSeconds(30);
        var last = projection.Apply(S(new RunFinished { RunId = "r1", OccurredAt = finishedAt, Outcome = RunOutcome.Failed, Error = "boom" }));

        Assert.NotNull(last);
        Assert.Equal("claude-haiku-5-5", last.Model);
        Assert.Equal(2, last.ToolCalls);
        Assert.Equal(4, last.Turns);
        Assert.Equal(0.01m, last.CostUsd);
        Assert.Equal(RunStatus.Failed, last.Status);
        Assert.Equal("boom", last.Error);
        Assert.Equal(finishedAt, last.FinishedAt);
        Assert.Equal(6, projection.LastSequence);
    }

    [Theory]
    [InlineData(RunOutcome.Completed, RunStatus.Completed)]
    [InlineData(RunOutcome.Stopped, RunStatus.Stopped)]
    [InlineData(RunOutcome.Failed, RunStatus.Failed)]
    public void Outcome_maps_to_status(RunOutcome outcome, RunStatus expected)
    {
        var projection = new RunsProjection();
        projection.Apply(S(Started("r1")));
        projection.Apply(S(new RunFinished { RunId = "r1", Outcome = outcome }));

        Assert.Equal(expected, projection.Find("r1")!.Status);
    }

    [Fact]
    public void Events_of_unknown_runs_are_ignored_and_runs_are_kept_apart()
    {
        var projection = new RunsProjection();
        Assert.Null(projection.Apply(S(new ToolCall { RunId = "ghost", ToolCallId = "a", ToolName = "Read", InputJson = "{}" })));

        projection.Apply(S(Started("r1")));
        projection.Apply(S(Started("r2")));
        projection.Apply(S(new ToolCall { RunId = "r2", ToolCallId = "a", ToolName = "Read", InputJson = "{}" }));

        Assert.Equal(2, projection.Runs.Count);
        Assert.Equal(0, projection.Find("r1")!.ToolCalls);
        Assert.Equal(1, projection.Find("r2")!.ToolCalls);
    }

    [Fact]
    public void Summary_knows_the_branch_worktree_and_committed_changes()
    {
        var projection = new RunsProjection();
        projection.Apply(S(Started("r1") with { HostProcessId = 42 }));
        projection.Apply(S(new WorktreeCreated { RunId = "r1", RepositoryRoot = "/repo", Path = "/worktrees/r1", Branch = "galley/r1", BaseRef = "HEAD", BaseCommit = "base" }));
        projection.Apply(S(new ChangesCommitted { RunId = "r1", Branch = "galley/r1", Commit = "abc", FilesChanged = 2, Insertions = 10, Deletions = 1 }));

        var run = projection.Find("r1")!;
        Assert.Equal(42, run.HostProcessId);
        Assert.Equal("galley/r1", run.Branch);
        Assert.Equal("/worktrees/r1", run.WorktreePath);
        Assert.Equal("abc", run.Commit);
        Assert.Equal((2, 10, 1), (run.FilesChanged, run.Insertions, run.Deletions));
    }

    [Fact]
    public void A_stop_request_marks_a_running_run_until_it_finishes()
    {
        var projection = new RunsProjection();
        projection.Apply(S(Started("r1")));
        projection.Apply(S(new StopRequested { RunId = "r1", RequestedBy = "desktop" }));
        Assert.True(projection.Find("r1")!.StopRequested);

        projection.Apply(S(new RunFinished { RunId = "r1", Outcome = RunOutcome.Stopped }));
        Assert.False(projection.Find("r1")!.StopRequested);
    }
}
