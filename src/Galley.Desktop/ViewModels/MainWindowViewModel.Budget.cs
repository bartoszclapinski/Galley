using Galley.Core.Review;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// The daily budget in the app. The rule itself lives in <see cref="DailyBudget"/> and is enforced again by the
/// command line that every run, retro and evaluation is started through; here it explains itself before the
/// owner clicks, and stops anything from being recorded (a send back) for work that could not start.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Why work that may spend <paramref name="plannedUsd"/> cannot start now, or null when it can.</summary>
    private string? BudgetRefusal(decimal plannedUsd)
    {
        var (spent, reserved) = DailyBudget.Today(_projection.Runs, CostSummary.Other(_retros, _assistant), _now(), TimeZoneInfo.Local, _isHostAlive);
        return DailyBudget.Refusal(_config.DailyBudgetUsd, spent, reserved, plannedUsd);
    }

    private void EnsureBudget(decimal plannedUsd)
    {
        if (BudgetRefusal(plannedUsd) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }
    }

    /// <summary>What the run set up in the start fields may spend (0 when the budget field is not a valid amount).</summary>
    private decimal PlannedRunUsd =>
        TryParseBudget(StartBudget, out var budget)
            ? DailyBudget.Planned(budget, StartAgent, ReviewModelForLaunch == IntentReview.Off ? null : StartReviewAgent)
            : 0;
}
