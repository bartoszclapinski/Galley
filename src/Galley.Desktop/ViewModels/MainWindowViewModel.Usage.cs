using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Projects;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>One day in "Spend per day".</summary>
public sealed record DayBarViewModel(string Label, double Height, string Amount, bool IsToday, bool IsOver, string Tip);

/// <summary>One limit window on the Usage screen.</summary>
public sealed record LimitRowViewModel(string Label, double Fraction, string Percent, string Resets, string Note)
{
    public bool IsHigh => Fraction >= 0.8;
}

/// <summary>A row of "By role" or "By project": what was spent and its share of the 30 days.</summary>
public sealed record UsageRowViewModel(string Name, string Detail, string Count, string Tokens, string Today, string Week, string Month, double Share, string ShareText, bool IsCurrent = false);

/// <summary>
/// Usage: where the money and the limits went, across all projects (the budget and the limits are shared).
/// Everything is summed from the event log: runs, reviews, evaluations, retros and the Assistant.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const int UsageDays = 30;
    private const int ChartDays = 14;
    private const double ChartHeight = 110;

    /// <summary>One thing that cost something. Cost is null when the agent reports none (plan billing).</summary>
    private sealed record Spend(DateTimeOffset At, string? ProjectPath, string Role, string Agent, string Model, decimal? Cost, long Tokens);

    public bool IsUsageScreen => SelectedProject is not null && Screen == ProjectScreen.Usage;

    public ObservableCollection<DayBarViewModel> UsageDaysBars { get; } = [];
    public ObservableCollection<LimitRowViewModel> UsageLimits { get; } = [];
    public ObservableCollection<UsageRowViewModel> UsageByRole { get; } = [];
    public ObservableCollection<UsageRowViewModel> UsageByProject { get; } = [];

    [ObservableProperty] public partial string UsageToday { get; set; } = "$0.00";
    [ObservableProperty] public partial string UsageTodayText { get; set; } = "";
    [ObservableProperty] public partial double UsageBudgetFraction { get; set; }
    [ObservableProperty] public partial string UsageWeek { get; set; } = "$0.00";
    [ObservableProperty] public partial string UsageWeekText { get; set; } = "";
    [ObservableProperty] public partial string UsageMonth { get; set; } = "$0.00";
    [ObservableProperty] public partial string UsageMonthText { get; set; } = "";
    [ObservableProperty] public partial string UsagePlanTokens { get; set; } = "–";
    [ObservableProperty] public partial string UsagePlanText { get; set; } = "";
    [ObservableProperty] public partial string UsageChartText { get; set; } = "";
    [ObservableProperty] public partial string UsageLimitsText { get; set; } = "";

    [RelayCommand]
    private void ShowUsage()
    {
        ShowRuns();
        Screen = ProjectScreen.Usage;
    }

    private string? _usageKey;

    /// <summary>Rebuilds the screen only when something that costs was added, or the day changed.</summary>
    private void RefreshUsageIfChanged()
    {
        if (!IsUsageScreen)
        {
            return;
        }

        var now = _now();
        var key = $"{SelectedProject?.Path}|{_projection.LastSequence}|{_retros.Retros.Count(r => r.Finished is not null)}|{_assistant.Conversations.Sum(c => c.Messages.Count)}|{now.ToLocalTime():yyyyMMddHHmm}|{_config.DailyBudgetUsd}";
        if (key != _usageKey)
        {
            _usageKey = key;
            RefreshUsage(now);
        }
    }

    private List<Spend> AllSpend()
    {
        var spend = new List<Spend>();
        foreach (var run in _projection.Runs)
        {
            var path = ProjectPaths.Normalize(run.RepositoryRoot ?? run.WorkingDirectory);
            var review = run.Review?.CostUsd;
            var reports = AgentNames.ReportsCost(run.Agent);

            // A run's cost includes its review; here they are told apart.
            // Money counts on the day it was reported: the agent's when the run ended, a review's when it was done (it may be done again days later).
            spend.Add(new Spend(run.FinishedAt ?? run.StartedAt, path, run.EvaluationId is null ? "author" : "evaluation", run.Agent, run.RequestedModel ?? run.Model ?? "default",
                run.EstimatedCostUsd(_isHostAlive) is { } guess ? guess // ended without reporting: its whole budget, as the daily budget counts it
                : reports && run.CostUsd is { } total ? Math.Max(0, total - (review ?? 0)) : null, run.Tokens));
            if (run.Review is { } r && (review is not null || r.Error is null))
            {
                spend.Add(new Spend(r.OccurredAt, path, "reviewer", r.Agent, r.Model ?? "default", review, 0));
            }
        }

        foreach (var retro in _retros.Retros)
        {
            if (retro.Finished is { } f)
            {
                spend.Add(new Spend(retro.StartedAt, ProjectPaths.Normalize(retro.ProjectPath), "retro", f.Agent, f.Model ?? "default", f.CostUsd, f.Tokens));
            }
        }

        foreach (var message in _assistant.Conversations.SelectMany(c => c.Messages))
        {
            if (message.Role == "assistant" && (message.CostUsd is not null || message.Tokens > 0))
            {
                spend.Add(new Spend(message.OccurredAt, null, "assistant", message.Agent ?? "assistant", message.Model ?? "default", message.CostUsd, message.Tokens));
            }
        }

        return spend;
    }

    private void RefreshUsage(DateTimeOffset now)
    {
        DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(at.ToLocalTime().DateTime);
        var today = Day(now);
        var all = AllSpend();
        var month = all.Where(s => Day(s.At) > today.AddDays(-UsageDays) && Day(s.At) <= today).ToList();
        var week = month.Where(s => Day(s.At) > today.AddDays(-7)).ToList();
        var day = month.Where(s => Day(s.At) == today).ToList();
        decimal Usd(IEnumerable<Spend> items) => items.Sum(s => s.Cost ?? 0);
        var budget = _config.DailyBudgetUsd;

        // Tiles.
        UsageToday = Money(Usd(day));
        UsageTodayText = budget > 0
            ? _budgetWarning is { } warning ? warning + " When it is used up, new runs and retros wait; the Assistant still answers." : $"of {Money(budget)} daily budget · when it is used up, new runs and retros wait; the Assistant still answers"
            : "no daily budget · nothing limits a day's spending; set one below";
        if (CostSummary.Of(_projection.Runs, now, TimeZoneInfo.Local, isHostAlive: _isHostAlive).EstimatedTodayUsd is > 0 and var estimate)
        {
            UsageTodayText += $" {Money(estimate)} of today is an estimate: runs that ended without reporting their cost count their whole budget.";
        }
        UsageBudgetFraction = budget > 0 ? (double)Math.Min(1m, Usd(day) / budget) : 0;
        UsageWeek = Money(Usd(week));
        UsageWeekText = $"{Money(Usd(week) / 7)} a day on average";
        UsageMonth = Money(Usd(month));
        var runs = month.Count(s => s.Role is "author");
        UsageMonthText = runs == 0 ? "no runs" : $"{runs} run{(runs == 1 ? "" : "s")} · {Money(Usd(month.Where(s => s.Role is "author" or "reviewer")) / runs)} per run with review";
        var plan = month.Where(s => s.Cost is null && s.Tokens > 0).ToList();
        UsagePlanTokens = plan.Count == 0 ? "–" : TokensText(plan.Sum(s => s.Tokens));
        UsagePlanText = plan.Count == 0
            ? "every agent reported its cost in USD"
            : string.Join(", ", plan.Select(s => s.Agent).Distinct()) + " · billed by its plan, not in USD";

        // Spend per day.
        var days = Enumerable.Range(0, ChartDays).Select(i => today.AddDays(i - ChartDays + 1))
            .Select(d => (Date: d, Usd: Usd(month.Where(s => Day(s.At) == d)))).ToList();
        var top = Math.Max(0.01m, days.Max(d => d.Usd));
        UsageDaysBars.Clear();
        foreach (var d in days)
        {
            UsageDaysBars.Add(new DayBarViewModel(
                d.Date.ToString(d.Date.Day == 1 || d == days[0] ? "d MMM" : "%d", CultureInfo.InvariantCulture),
                d.Usd > 0 ? Math.Max(2, ChartHeight * (double)(d.Usd / top)) : 0,
                d.Usd > 0 ? d.Usd.ToString("0.00", CultureInfo.InvariantCulture) : "",
                d.Date == today,
                budget > 0 && d.Usd > budget,
                $"{d.Date.ToString("ddd d MMM", CultureInfo.InvariantCulture)}: {Money(d.Usd)}"));
        }

        var best = days.MaxBy(d => d.Usd);
        UsageChartText = best.Usd == 0
            ? $"nothing spent in {ChartDays} days · daily budget {Money(budget)}"
            : $"highest {Money(best.Usd)} on {best.Date.ToString("ddd d MMM", CultureInfo.InvariantCulture)} · daily budget {Money(budget)} · red = over budget";

        // Limits.
        UsageLimits.Clear();
        foreach (var (agent, limits) in _projection.Limits.OrderBy(l => l.Key))
        {
            foreach (var window in limits.Windows)
            {
                UsageLimits.Add(LimitRow(agent, window, limits.OccurredAt, now));
            }
        }

        var reported = _projection.Limits.Values.Select(l => l.OccurredAt).DefaultIfEmpty().Max();
        UsageLimitsText = UsageLimits.Count == 0
            ? "No limits reported yet. Claude Code reports them during a run; Cursor reports none, so its runs are capped by time."
            : $"As of the last report ({(now - reported < TimeSpan.FromMinutes(1) ? "just now" : ProjectViewModel.Ago(now - reported) + " ago")}). Cursor reports no limits; its runs are capped by time.";

        // By role and by project.
        var total = Usd(month);
        UsageRowViewModel Row(string name, string detail, List<Spend> items, bool current = false, string? count = null)
        {
            var usd = Usd(items);
            var tokens = items.Sum(s => s.Tokens);
            var share = total > 0 ? (double)(usd / total) : 0;
            return new UsageRowViewModel(name, detail, count ?? items.Count.ToString(CultureInfo.InvariantCulture), tokens > 0 ? TokensText(tokens) : "—",
                Amount(items.Where(s => Day(s.At) == today)), Amount(items.Where(s => Day(s.At) > today.AddDays(-7))), Amount(items),
                share, total > 0 && usd > 0 ? Percent(share) : "—", current);
        }

        string Amount(IEnumerable<Spend> items)
        {
            var list = items.ToList();
            var usd = Usd(list);
            return usd >= 0.005m ? usd.ToString("0.00", CultureInfo.InvariantCulture)
                : usd > 0 ? "<0.01"
                : list.Any(s => s.Cost is null && s.Tokens > 0) ? "plan"
                : "—";
        }

        string[] order = ["author", "reviewer", "evaluation", "retro", "assistant"];
        UsageByRole.Clear();
        foreach (var group in month.GroupBy(s => (s.Role, s.Agent, s.Model)).OrderBy(g => Array.IndexOf(order, g.Key.Role)).ThenByDescending(g => Usd(g)))
        {
            UsageByRole.Add(Row(group.Key.Role, $"{group.Key.Agent} · {group.Key.Model}", [.. group]));
        }

        UsageByProject.Clear();
        foreach (var project in Projects)
        {
            var items = month.Where(s => s.ProjectPath is not null && ProjectPaths.Same(s.ProjectPath, project.Path)).ToList();
            if (items.Count > 0 || project.IsRegistered)
            {
                UsageByProject.Add(Row(project.Name, "", items, project == SelectedProject, items.Count(s => s.Role == "author").ToString(CultureInfo.InvariantCulture)));
            }
        }

        var assistant = month.Where(s => s.ProjectPath is null).ToList();
        if (assistant.Count > 0)
        {
            UsageByProject.Add(Row("Assistant", "all projects", assistant, count: "—"));
        }
    }

    private static LimitRowViewModel LimitRow(string agent, Galley.Core.Events.LimitWindow window, DateTimeOffset reportedAt, DateTimeOffset now)
    {
        var name = agent == AgentNames.ClaudeCode ? "claude" : agent;
        TimeSpan? length = window.Name switch { "five_hour" => TimeSpan.FromHours(5), "seven_day" => TimeSpan.FromDays(7), _ => null };
        var label = $"{name} · {window.Name switch { "five_hour" => "5-hour window", "seven_day" => "7-day window", var other => other }}";
        var fraction = Math.Clamp(window.Utilization, 0, 1);
        if (window.ResetsAt is not { } resets)
        {
            return new LimitRowViewModel(label, fraction, Percent(window.Utilization), "", "");
        }

        if (resets <= now)
        {
            return new LimitRowViewModel(label, 0, "–", "has reset since the last report", $"was {Percent(window.Utilization)}");
        }

        var at = resets.ToLocalTime().ToString(resets - now < TimeSpan.FromDays(1) ? "HH:mm" : "ddd HH:mm", CultureInfo.InvariantCulture);
        var note = "";
        if (length is { } whole)
        {
            // The pace so far, carried to the end of the window.
            var elapsed = whole - (resets - reportedAt);
            if (elapsed > whole / 10 && elapsed < whole)
            {
                var projected = window.Utilization * whole.TotalSeconds / elapsed.TotalSeconds;
                note = $"at this pace about {Percent(Math.Min(projected, 9.99))} by reset";
            }
        }

        return new LimitRowViewModel(label, fraction, Percent(window.Utilization), "resets " + at, note);
    }

    private static string TokensText(long tokens) => tokens >= 1_000_000
        ? (tokens / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M tok"
        : (tokens / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k tok";
}
