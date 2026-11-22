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
    public void Work_starts_only_when_the_budget_covers_what_it_may_spend(double daily, double spent, double reserved, double planned, bool refused) =>
        Assert.Equal(refused, DailyBudget.Refusal((decimal)daily, (decimal)spent, (decimal)reserved, (decimal)planned) is not null);

    [Fact]
    public void The_refusal_says_what_stands_in_the_way()
    {
        Assert.StartsWith("Today's budget ($20.00) is used up.", DailyBudget.Refusal(20, 20, 0, 1));
        Assert.Contains("$10.00 spent, $8.00 held by work in progress, and this may spend $3.00", DailyBudget.Refusal(20, 10, 8, 3));
    }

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
}
