using Galley.Core.Events;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Runs;

public sealed class PlanTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    private static TicketFile File(string id, string title = "From file") =>
        new($"/repo/.galley/tickets/{id}.md", new Ticket { Id = id, Title = title }, null);

    private static RunSummary Run(string ticketId, RunStatus status, int minutes = 0, decimal? cost = null) => new()
    {
        RunId = $"{ticketId}-{minutes}", TicketId = ticketId, TicketTitle = "From run", Agent = "claude-code",
        WorkingDirectory = "/repo", RepositoryRoot = "/repo", StartedAt = T0.AddMinutes(minutes), Status = status, CostUsd = cost,
    };

    private static readonly Func<RunSummary, bool> Alive = _ => true;

    [Theory]
    [InlineData(null, TicketState.Planned)]
    [InlineData(RunStatus.Running, TicketState.Running)]
    [InlineData(RunStatus.Completed, TicketState.NeedsYou)]
    [InlineData(RunStatus.Failed, TicketState.Failed)]
    [InlineData(RunStatus.Stopped, TicketState.Stopped)]
    public void State_follows_the_latest_run(RunStatus? latest, TicketState expected)
    {
        var runs = latest is { } status ? [Run("T-1", RunStatus.Failed, 0), Run("T-1", status, 5)] : Array.Empty<RunSummary>();

        var item = Assert.Single(Plan.Build([File("T-1")], runs, Alive));

        Assert.Equal(expected, item.State);
    }

    private static TicketDecided Decided(string runId, TicketDecision decision, DateTimeOffset at) =>
        new() { RunId = runId, TicketId = "T-1", Decision = decision, DecidedBy = "desktop", OccurredAt = at };

    [Fact]
    public void A_completed_run_with_a_pull_request_is_in_review()
    {
        var run = Run("T-1", RunStatus.Completed) with { Branch = "galley/a", PullRequestNumber = 7, PullRequestUrl = "https://x/pull/7" };

        var item = Assert.Single(Plan.Build([File("T-1")], [run], Alive));

        Assert.Equal(TicketState.InReview, item.State);
        Assert.Equal((7, "https://x/pull/7"), (item.PullRequestNumber, item.PullRequestUrl));
    }

    [Fact]
    public void A_later_round_on_the_same_branch_keeps_the_pull_request()
    {
        var round1 = Run("T-1", RunStatus.Completed, 0) with { Branch = "galley/a", PullRequestNumber = 7 };
        var round2 = Run("T-1", RunStatus.Completed, 10) with { Branch = "galley/a", Round = 2 };

        var item = Assert.Single(Plan.Build([File("T-1")], [round1, round2], Alive));

        Assert.Equal(TicketState.InReview, item.State);
        Assert.Equal(7, item.PullRequestNumber);
    }

    [Theory]
    [InlineData(TicketDecision.Merged, TicketState.Done)]
    [InlineData(TicketDecision.Dropped, TicketState.Dropped)]
    public void A_decision_closes_the_ticket(TicketDecision decision, TicketState expected)
    {
        var run = Run("T-1", RunStatus.Completed) with { Decision = Decided("T-1-0", decision, T0.AddMinutes(30)) };

        Assert.Equal(expected, Assert.Single(Plan.Build([File("T-1")], [run], Alive)).State);
    }

    [Fact]
    public void A_decision_made_before_the_latest_run_no_longer_applies()
    {
        var sentBack = Run("T-1", RunStatus.Completed, 0) with { Decision = Decided("T-1-0", TicketDecision.SentBack, T0.AddMinutes(5)) };
        var round2 = Run("T-1", RunStatus.Running, 10);

        var item = Assert.Single(Plan.Build([File("T-1")], [sentBack, round2], Alive));

        Assert.Equal(TicketState.Running, item.State);
        Assert.Null(item.Decision);
    }

    [Fact]
    public void A_running_run_with_a_dead_host_is_abandoned()
    {
        var item = Assert.Single(Plan.Build([File("T-1")], [Run("T-1", RunStatus.Running)], _ => false));

        Assert.Equal(TicketState.Abandoned, item.State);
    }

    [Fact]
    public void Item_sums_runs_and_points_at_the_latest()
    {
        var item = Assert.Single(Plan.Build(
            [File("T-1", "Real title")],
            [Run("T-1", RunStatus.Failed, 0, 0.10m), Run("T-1", RunStatus.Completed, 9, 0.05m), Run("T-1", RunStatus.Stopped, 3, null)],
            Alive));

        Assert.Equal("Real title", item.Title);
        Assert.Equal(3, item.RunCount);
        Assert.Equal(0.15m, item.TotalCostUsd);
        Assert.Equal("T-1-9", item.LatestRun?.RunId);
        Assert.Equal("/repo/.galley/tickets/T-1.md", item.SourcePath);
    }

    [Fact]
    public void Tickets_known_only_from_runs_stay_visible()
    {
        var items = Plan.Build([File("T-1")], [Run("T-9", RunStatus.Completed)], Alive);

        var orphan = Assert.Single(items, i => i.TicketId == "T-9");
        Assert.Null(orphan.SourcePath);
        Assert.Equal("From run", orphan.Title);
        Assert.Equal(TicketState.NeedsYou, orphan.State);
    }

    [Fact]
    public void Broken_ticket_files_are_skipped()
    {
        Assert.Empty(Plan.Build([new TicketFile("/repo/x.md", null, "bad")], [], Alive));
    }

    [Fact]
    public void Runs_belong_to_the_repository_they_worked_on()
    {
        var run = Run("T-1", RunStatus.Completed) with { WorkingDirectory = Path.Combine(Path.GetTempPath(), "repo", "sub") , RepositoryRoot = Path.Combine(Path.GetTempPath(), "repo") };

        Assert.True(Plan.BelongsTo(run, Path.Combine(Path.GetTempPath(), "repo") + Path.DirectorySeparatorChar));
        Assert.False(Plan.BelongsTo(run, Path.Combine(Path.GetTempPath(), "other")));
    }

    [Fact]
    public void Costs_are_summed_per_local_day_and_week()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        RunSummary At(DateTimeOffset start, decimal cost) => Run("T", RunStatus.Completed, cost: cost) with { StartedAt = start };

        var summary = CostSummary.Of(
        [
            At(now.AddHours(-1), 1m),                                   // today
            At(new DateTimeOffset(2026, 11, 19, 23, 0, 0, TimeSpan.Zero), 2m), // 01:00 on the 20th in +2: today
            At(now.AddDays(-3), 4m),                                    // this week
            At(now.AddDays(-10), 8m),                                   // older
        ], now, zone);

        Assert.Equal(3m, summary.TodayUsd);
        Assert.Equal(7m, summary.Last7DaysUsd);
    }

    [Fact]
    public void Projection_keeps_the_latest_limits_per_agent()
    {
        var projection = new RunsProjection();
        LimitsReported Limits(double used, int minute) => new()
        {
            RunId = "r", Agent = "claude-code", OccurredAt = T0.AddMinutes(minute),
            Windows = [new LimitWindow { Name = "five_hour", Utilization = used }],
        };

        projection.Apply(new StoredEvent(1, Limits(0.2, 5)));
        projection.Apply(new StoredEvent(2, Limits(0.1, 1))); // older report arriving later

        Assert.Equal(0.2, projection.Limits["claude-code"].Windows[0].Utilization);
    }
}
