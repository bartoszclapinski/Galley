using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Projects;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// The owner's limits, all in one place (Usage screen) and all set the same way: none by default; tick the box,
/// type the limit, press Set. He sets them once instead of typing an amount at every action.
/// </summary>
public sealed partial class MainWindowViewModel
{
    public ObservableCollection<LimitViewModel> LimitSettings { get; } = [];

    private void BuildLimits()
    {
        if (LimitSettings.Count > 0)
        {
            return;
        }

        LimitViewModel Money(string title, string hint, Func<GalleyConfig, decimal> read, Func<GalleyConfig, decimal, GalleyConfig> write) =>
            new(title, "$", hint, whole: false, read, write, SaveLimitAsync);
        LimitViewModel Count(string title, string unit, string hint, Func<GalleyConfig, int> read, Func<GalleyConfig, int, GalleyConfig> write) =>
            new(title, unit, hint, whole: true, c => read(c), (c, v) => write(c, (int)v), SaveLimitAsync);

        LimitSettings.Add(Money("Daily budget", "What all agents together may spend in a day. Work it does not cover waits for Resume paused; nothing is charged past it.",
            c => c.DailyBudgetUsd, (c, v) => c with { DailyBudgetUsd = v }));
        LimitSettings.Add(Money("Budget per run", "What one run (the agent and its review) may spend; it is what the start field suggests, and what the Assistant and plans use. Off: the start field suggests $1.00 (type 0 there for what is left of the day).",
            c => c.RunBudgetUsd, (c, v) => c with { RunBudgetUsd = v }));
        LimitSettings.Add(Money("Assistant, per answer", "What one answer of the Assistant may spend. Off: no limit per answer (its cost still counts in the day's budget).",
            c => c.AssistantBudgetUsd, (c, v) => c with { AssistantBudgetUsd = v }));
        LimitSettings.Add(Count(RoundLimitTitle, "rounds", "Past this many rounds you are asked before a ticket is sent back again.",
            c => c.RoundLimit, (c, v) => c with { RoundLimit = v }));
        LimitSettings.Add(Count("Time per run", "min", "How long an agent may work on one run; then it is paused with its work committed. Off: 20 minutes for agents that report no cost (Cursor), no limit for the others.",
            c => c.TimeLimitMinutes, (c, v) => c with { TimeLimitMinutes = v }));
    }

    /// <summary>Shows the limits as they are saved; a limit the owner is in the middle of changing is left as he has it.</summary>
    private void SyncLimits()
    {
        BuildLimits();
        foreach (var limit in LimitSettings)
        {
            limit.Show(_config);
        }
    }

    private async Task SaveLimitAsync(LimitViewModel limit)
    {
        if (limit.Value() is not { } value)
        {
            StatusText = limit.Whole ? $"{limit.Title}: type a whole number." : $"{limit.Title}: type an amount in USD, e.g. 40.";
            return;
        }

        try
        {
            var config = limit.Write(await GalleyConfig.LoadAsync(_configPath), value);
            await config.SaveAsync(_configPath);
            _config = config;
            limit.Show(_config, force: true);
            StatusText = value > 0 ? $"{limit.Title}: limit set to {limit.Text}{(limit.Unit == "$" ? " USD" : " " + limit.Unit)}." : $"{limit.Title}: no limit.";
            OnPropertyChanged(nameof(DailyBudgetPlaceholder));
            OnPropertyChanged(nameof(RoundLimitPlaceholder));
            await RefreshAsync();
            RefreshWorkflow(); // the rules there quote the round limit
        }
        catch (IOException e)
        {
            StatusText = $"{limit.Title} could not be saved: {e.Message}";
        }
    }

    /// <summary>
    /// What a single run may spend when nothing more specific says: the project's budget, else the owner's budget per
    /// run, else 0 = no amount of its own (what is left of the day; nothing at all limits it without a daily budget).
    /// "No limit" on the Usage screen means exactly that, not a dollar Galley made up.
    /// </summary>
    private decimal RunBudgetOrOpen(ProjectConfig? project) => project?.BudgetUsd ?? Math.Max(_config.RunBudgetUsd, 0);
}

/// <summary>One limit on the Usage screen: a tick (is there a limit at all), the amount, and Set.</summary>
public sealed partial class LimitViewModel(
    string title, string unit, string hint, bool whole,
    Func<GalleyConfig, decimal> read, Func<GalleyConfig, decimal, GalleyConfig> write, Func<LimitViewModel, Task> save) : ObservableObject
{
    public string Title { get; } = title;
    public string Unit { get; } = unit;
    public string Hint { get; } = hint;
    public bool Whole { get; } = whole;

    /// <summary>Ticked: there is a limit, and the field holds it. Not ticked: no limit, the field is greyed out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool IsOn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial string Text { get; set; } = "";

    private decimal _saved;

    /// <summary>What is on screen differs from what is saved: Set does something.</summary>
    public bool IsChanged => Value() != _saved;

    public string StateText => _saved > 0 ? "" : "no limit";

    /// <summary>The limit as typed: 0 when not ticked, null when the field does not hold a usable number.</summary>
    public decimal? Value()
    {
        if (!IsOn)
        {
            return 0;
        }

        var typed = Text.Trim().TrimStart('$').Replace(',', '.');
        return decimal.TryParse(typed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value > 0 && value < 1_000_000
            && (!Whole || value == Math.Floor(value)) ? value : null;
    }

    public GalleyConfig Write(GalleyConfig config, decimal value) => write(config, value);

    /// <summary>Shows the saved limit, unless the owner is changing it right now.</summary>
    public void Show(GalleyConfig config, bool force = false)
    {
        var saved = read(config);
        if (!force && saved == _saved)
        {
            return; // nothing new in the settings: what he typed or ticked stays
        }

        _saved = saved;
        IsOn = saved > 0;
        Text = saved > 0 ? saved.ToString(Whole ? "0" : "0.00", CultureInfo.InvariantCulture) : "";
        OnPropertyChanged(nameof(IsChanged));
        OnPropertyChanged(nameof(StateText));
    }

    [RelayCommand]
    private Task Set() => save(this);
}
