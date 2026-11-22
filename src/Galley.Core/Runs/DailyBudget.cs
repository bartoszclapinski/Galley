using System.Globalization;
using Galley.Core.Agents;

namespace Galley.Core.Runs;

/// <summary>
/// The daily budget: the one rule for "may this be started?". Going over the budget is the owner's decision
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
        return (CostSummary.Of(all, now, zone, other).TodayUsd, reserved);
    }

    /// <summary>
    /// Why work that may spend <paramref name="planned"/> USD cannot start now, or null when it can.
    /// Work that spends no USD (an agent billed by its plan) is never held.
    /// </summary>
    public static string? Refusal(decimal dailyBudget, decimal spent, decimal reserved, decimal planned)
    {
        if (planned <= 0 || spent + reserved + planned <= dailyBudget)
        {
            return null;
        }

        const string WayOut = "raise daily_budget_usd in projects.json, or use an agent billed by its plan (Cursor).";
        return spent >= dailyBudget
            ? $"Today's budget ({Money(dailyBudget)}) is used up. To go on, {WayOut}"
            : $"Today's budget ({Money(dailyBudget)}) does not cover this: {Money(spent)} spent"
              + (reserved > 0 ? $", {Money(reserved)} held by work in progress" : "")
              + $", and this may spend {Money(planned)}. Lower its budget, {WayOut}";
    }

    /// <summary>What a run may spend in USD: its budget when its author or its reviewer reports cost, else nothing.</summary>
    public static decimal Planned(decimal budget, string agent, string? reviewAgent) =>
        AgentNames.ReportsCost(agent) || reviewAgent is not null && AgentNames.ReportsCost(reviewAgent) ? budget : 0;

    private static string Money(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
}
