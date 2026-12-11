using System.Globalization;
using Galley.Core.Agents;

namespace Galley.Core.Runs;

/// <summary>
/// The daily budget: the one rule for "may this be started?". The owner sets it once, or not at all: 0 means
/// no daily limit, and then nothing is held here. Going over a budget that is set is the owner's decision
/// and no one else's, so everything that spends money asks here first — the command line when it starts a run,
/// a retro or an evaluation (and so every way of starting them: the app, the Assistant, voice, a terminal),
/// and the app before it records anything.
/// </summary>
public static class DailyBudget
{
    /// <summary>Today's money: what was spent, and what work that is still going on may yet spend of its own budget.</summary>
    public static (decimal Spent, decimal Reserved) Today(
        IEnumerable<RunSummary> runs,
        IEnumerable<(DateTimeOffset At, decimal Usd)> other,
        DateTimeOffset now,
        TimeZoneInfo zone,
        Func<RunSummary, bool> isHostAlive)
    {
        var all = runs.ToList();
        var reserved = all
            .Where(r => r.Status == RunStatus.Running && r.BudgetUsd is not null && isHostAlive(r))
            .Sum(r => Math.Max(0, r.BudgetUsd!.Value - (r.CostUsd ?? 0)));
        return (CostSummary.Of(all, now, zone, other, isHostAlive).TodayUsd, reserved);
    }

    /// <summary>
    /// Why work that may spend <paramref name="planned"/> USD cannot start now, or null when it can.
    /// Work that spends no USD (an agent billed by its plan) is never held.
    /// </summary>
    public static string? Refusal(decimal dailyBudget, decimal spent, decimal reserved, decimal planned)
    {
        if (dailyBudget <= 0 || planned <= 0 || spent + reserved + planned <= dailyBudget)
        {
            return null;
        }

        const string WayOut = "raise the daily budget (Usage screen in the app, or daily_budget_usd in projects.json), or use an agent billed by its plan (Cursor).";
        return spent >= dailyBudget
            ? $"Today's budget ({Money(dailyBudget)}) is used up. To go on, {WayOut}"
            : $"Today's budget ({Money(dailyBudget)}) does not cover this: {Money(spent)} spent"
              + (reserved > 0 ? $", {Money(reserved)} held by work in progress" : "")
              + $", and this may spend {Money(planned)}. Lower its budget, {WayOut}";
    }

    /// <summary>What is left of the day after what was spent and what running work holds, in whole cents; null = no daily limit.</summary>
    public static decimal? Left(decimal dailyBudget, decimal spent, decimal reserved) =>
        dailyBudget <= 0 ? null : Math.Floor((dailyBudget - spent - reserved) * 100) / 100;

    /// <summary>
    /// Whether the day's budget covers a run that is going on. A run with its own budget is among the reserved
    /// ones already; an open one holds nothing back, so what it was granted is counted here (none granted = it
    /// started without any limit, which a daily budget never covers).
    /// </summary>
    public static bool Covers(decimal dailyBudget, decimal spent, decimal reserved, bool openBudget, decimal? granted) =>
        dailyBudget <= 0
        || (openBudget ? granted is { } usd && spent + reserved + usd <= dailyBudget : spent + reserved <= dailyBudget);

    /// <summary>The share of the daily budget from which the owner is told how little is left.</summary>
    public const decimal WarnAt = 0.8m;

    /// <summary>One line once most of the daily budget is spent or held (null before that, and without a daily limit).</summary>
    public static string? Warning(decimal dailyBudget, decimal spent, decimal reserved) =>
        dailyBudget > 0 && spent + reserved >= dailyBudget * WarnAt
            ? $"{Money(Math.Max(0, dailyBudget - spent - reserved))} left of today's {Money(dailyBudget)} budget."
            : null;

    /// <summary>What a run may spend in USD: its budget when its author or its reviewer reports cost, else nothing.</summary>
    public static decimal Planned(decimal? budget, string agent, string? reviewAgent) =>
        budget is not > 0 ? 0 : AgentNames.ReportsCost(agent) || reviewAgent is not null && AgentNames.ReportsCost(reviewAgent) ? budget.Value : 0;

    private static string Money(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
}
