using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Runs;

public sealed class DailyBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(20, 10, 0, 3, false)]
    [InlineData(20, 17, 0, 3, false)] // exactly the budget is still within it
    [InlineData(20, 18, 0, 3, true)]
    [InlineData(20, 10, 8, 3, true)] // work in progress may still spend what is left
    [InlineData(20, 25, 0, 0, false)] // nothing in USD (a plan-billed agent) is never held
    [InlineData(0, 250, 40, 30, false)] // no daily budget: nothing is held
    public void Work_starts_only_when_the_budget_covers_what_it_may_spend(double daily, double spent, double reserved, double planned, bool refused) =>
        Assert.Equal(refused, DailyBudget.Refusal((decimal)daily, (decimal)spent, (decimal)reserved, (decimal)planned) is not null);

    [Fact]
    public void The_refusal_says_what_stands_in_the_way()
    {
        Assert.StartsWith("Today's budget ($20.00) is used up.", DailyBudget.Refusal(20, 20, 0, 1));
        Assert.Contains("$10.00 spent, $8.00 held by work in progress, and this may spend $3.00", DailyBudget.Refusal(20, 10, 8, 3));
    }

    [Fact]
    public void What_is_left_counts_spent_and_held_money_and_is_nothing_to_count_without_a_daily_budget()
    {
        Assert.Equal(1.99m, DailyBudget.Left(20, 10.004m, 8));
        Assert.Equal(-5m, DailyBudget.Left(20, 25, 0));
        Assert.Null(DailyBudget.Left(0, 25, 3));
    }

    [Fact]
    public void The_owner_is_warned_once_most_of_the_daily_budget_is_spent_or_held()
    {
        Assert.Null(DailyBudget.Warning(20, 15.99m, 0));
        Assert.Equal("$4.00 left of today's $20.00 budget.", DailyBudget.Warning(20, 16, 0));
        Assert.Equal("$1.00 left of today's $20.00 budget.", DailyBudget.Warning(20, 10, 9));
        Assert.Equal("$0.00 left of today's $20.00 budget.", DailyBudget.Warning(20, 25, 0));
        Assert.Null(DailyBudget.Warning(0, 500, 0)); // no daily budget, nothing to run out of
    }

    [Fact]
    public void A_run_without_a_budget_plans_to_hold_nothing()
    {
        Assert.Equal(0m, DailyBudget.Planned(null, "claude-code", "claude-code"));
        Assert.Equal(0m, DailyBudget.Planned(0m, "claude-code", null));
    }

    [Theory]
    [InlineData("1,50", 1.5)]
    [InlineData("0", null)]
    [InlineData("0,00", null)]
    public void A_typed_limit_is_an_amount_or_zero_for_none(string text, double? expected)
    {
        Assert.True(Usd.TryParseLimit(text, out var limit));
        Assert.Equal((decimal?)expected, limit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("1,000.50")]
    [InlineData("abc")]
    public void Anything_else_is_not_a_limit(string text) => Assert.False(Usd.TryParseLimit(text, out _));

    [Fact]
    public void Running_work_holds_the_rest_of_its_own_budget()
    {
        var projection = new RunsProjection();
        var sequence = 0L;
        void Add(RunEvent e) => projection.Apply(new StoredEvent(++sequence, e));
        void Start(string id, decimal? budget) => Add(new RunStarted { RunId = id, OccurredAt = Now, TicketId = id, TicketTitle = id, Agent = "claude-code", WorkingDirectory = "/p", BudgetUsd = budget });

        Start("live", 3m);
        Add(new UsageReported { RunId = "live", OccurredAt = Now, CostUsd = 1m });
        Start("dead", 3m); // its host is gone: it will spend nothing more
        Start("done", 3m);
        Add(new UsageReported { RunId = "done", OccurredAt = Now, CostUsd = 0.5m });
        Add(new RunFinished { RunId = "done", OccurredAt = Now, Outcome = RunOutcome.Completed });
        Start("plan", null); // billed by a plan: no USD budget

        var (spent, reserved) = DailyBudget.Today(projection.Runs, [(Now, 0.25m)], Now, TimeZoneInfo.Utc, r => r.RunId != "dead");

        Assert.Equal((1.75m, 2m), (spent, reserved));
    }

    [Theory]
    [InlineData("claude-code", null, 3)]
    [InlineData("cursor", "claude-code", 3)] // the reviewer spends USD
    [InlineData("cursor", "cursor", 0)]
    [InlineData("cursor", null, 0)]
    public void Only_agents_that_report_cost_plan_to_spend_usd(string agent, string? reviewAgent, double planned) =>
        Assert.Equal((decimal)planned, DailyBudget.Planned(3m, agent, reviewAgent));

    [Fact]
    public void A_lowered_daily_budget_no_longer_covers_a_run_started_under_a_bigger_one()
    {
        Assert.True(DailyBudget.Covers(0, 50, 0, openBudget: true, granted: null)); // no daily limit
        Assert.True(DailyBudget.Covers(20, 5, 0, openBudget: true, granted: 15)); // as when it started
        Assert.False(DailyBudget.Covers(1, 5, 0, openBudget: true, granted: 15)); // lowered under what is spent
        Assert.False(DailyBudget.Covers(10, 5, 0, openBudget: true, granted: 15)); // room left, but less than the run may spend
        Assert.False(DailyBudget.Covers(10, 0, 0, openBudget: true, granted: null)); // started without any limit
        Assert.True(DailyBudget.Covers(10, 5, 3, openBudget: false, granted: 3)); // its own budget is among the reserved
        Assert.False(DailyBudget.Covers(7, 5, 3, openBudget: false, granted: 3));
    }
}
