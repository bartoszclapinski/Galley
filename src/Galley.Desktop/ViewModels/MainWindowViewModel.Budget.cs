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

    /// <summary>A new daily budget, as typed on the Usage screen; the current one stands in the empty field.</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] public partial string DailyBudgetText { get; set; } = "";

    public string DailyBudgetPlaceholder => _config.DailyBudgetUsd > 0 ? _config.DailyBudgetUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "none";

    /// <summary>"0", "0.00", "0,0": the owner's way of saying "no limit".</summary>
    private static bool IsZero(string text) =>
        decimal.TryParse(text.Trim().TrimStart('$').Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var typed) && typed == 0;

    /// <summary>The daily budget is the owner's own limit: only he changes it, here or in projects.json.</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task SetDailyBudget()
    {
        if (!TryParseBudget(DailyBudgetText, out var budget) && !IsZero(DailyBudgetText))
        {
            StatusText = "The daily budget must be an amount in USD, e.g. 40, or 0 for no daily limit.";
            return;
        }

        try
        {
            var config = await Galley.Core.Projects.GalleyConfig.LoadAsync(_configPath);
            config = config with { DailyBudgetUsd = budget };
            await config.SaveAsync(_configPath);
            _config = config;
            DailyBudgetText = "";
            StatusText = budget > 0 ? $"Daily budget set to {Money(budget)}." : "No daily budget: nothing limits a day's spending.";
            OnPropertyChanged(nameof(DailyBudgetPlaceholder));
            await RefreshAsync();
        }
        catch (IOException e)
        {
            StatusText = $"The daily budget could not be saved: {e.Message}";
        }
    }

    /// <summary>A new round limit, as typed on the Usage screen; the current one stands in the empty field.</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] public partial string RoundLimitText { get; set; } = "";

    public string RoundLimitPlaceholder => _config.RoundLimit > 0 ? _config.RoundLimit.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none";

    /// <summary>How many rounds a ticket usually gets (0 = no limit); past it a send back is asked about first.</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task SetRoundLimit()
    {
        if (!int.TryParse(RoundLimitText.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var limit) || limit > 99)
        {
            StatusText = "The round limit must be a whole number, e.g. 3, or 0 for no limit.";
            return;
        }

        try
        {
            var config = await Galley.Core.Projects.GalleyConfig.LoadAsync(_configPath);
            config = config with { RoundLimit = limit };
            await config.SaveAsync(_configPath);
            _config = config;
            RoundLimitText = "";
            StatusText = limit > 0 ? $"Round limit set to {limit}: past it you are asked before a ticket is sent back again." : "No round limit.";
            OnPropertyChanged(nameof(RoundLimitPlaceholder));
            await RefreshAsync();
        }
        catch (IOException e)
        {
            StatusText = $"The round limit could not be saved: {e.Message}";
        }
    }

    /// <summary>
    /// The budget in the start field. 0 means "whatever is left of today's budget", worked out at the moment of
    /// the click; without a daily budget it means no limit at all (the owner set none).
    /// </summary>
    private bool TryRunBudget(out decimal budget) => RunBudget(out budget) is null;

    /// <summary>The budget to start a run with: the amount typed, or 0 for "what is left of the day" (the run then holds nothing back from others).</summary>
    private decimal RunBudgetToLaunch => TryParseBudget(RunBudgetText, out var own) ? own : 0;

    /// <summary>Why the budget field cannot be used as it stands, or null.</summary>
    private string? RunBudget(out decimal budget)
    {
        if (TryParseBudget(RunBudgetText, out budget))
        {
            return null;
        }

        if (!IsZero(RunBudgetText))
        {
            return "Budget must be an amount in USD, e.g. 1.00, or 0 for what is left of today's budget (no limit when there is no daily budget).";
        }

        var day = _config.DailyBudgetUsd;
        var (spent, reserved) = DailyBudget.Today(_projection.Runs, CostSummary.Other(_retros, _assistant), _now(), TimeZoneInfo.Local, _isHostAlive);
        if (DailyBudget.Left(day, spent, reserved) is not { } left)
        {
            budget = 0; // no daily budget either: nothing limits the run
            return null;
        }

        budget = Math.Max(left, 0); // nothing left: the run is held, not refused (see RunHoldReason)
        return null;
    }

    /// <summary>The start fields ask for a run without a budget of its own, which takes what is left of the day.</summary>
    private bool RunBudgetIsOpen => !TryParseBudget(RunBudgetText, out _) && IsZero(RunBudgetText);

    private bool RunSpendsUsd => DailyBudget.Planned(1m, StartAgent, ReviewModelForLaunch == IntentReview.Off ? null : StartReviewAgent) > 0;

    /// <summary>
    /// Why the run set up in the start fields would wait instead of starting: today's budget does not cover it.
    /// Null when it can start (or when something else is wrong with it; that is said elsewhere).
    /// </summary>
    private string? RunHoldReason =>
        RunBudget(out _) is not null ? null
        : BudgetRefusal(PlannedRunUsd) ?? (RunBudgetIsOpen && RunSpendsUsd ? NothingLeftToday() : null);

    /// <summary>Shown at the Start button: the run would not start now, it would wait.</summary>
    public string? StartHoldNote => StartBlockedReason is null && RunHoldReason is { } reason
        ? reason + " Start run puts it in the queue; Resume paused starts it." : null;

    /// <summary>What the run set up in the start fields may spend (0 when the budget field is not a valid amount).</summary>
    private decimal PlannedRunUsd =>
        TryRunBudget(out var budget)
            ? DailyBudget.Planned(budget, StartAgent, ReviewModelForLaunch == IntentReview.Off ? null : StartReviewAgent)
            : 0;
}
