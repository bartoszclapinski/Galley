using CommunityToolkit.Mvvm.Input;

namespace Galley.Desktop.ViewModels;

/// <summary>The Runs table (prototype: Line): one row per ticket, the selected one expanded in place.</summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>The latest tool calls of the selected run (prototype: STEPS).</summary>
    public IReadOnlyList<EventLineViewModel> StepLines => Lines.Where(l => l.IsTool).TakeLast(14).ToList();

    /// <summary>What the agent said and what failed lately (prototype: LIVE OUTPUT).</summary>
    public IReadOnlyList<EventLineViewModel> OutputLines => Lines.Where(l => !l.IsTool).TakeLast(12).ToList();

    public bool IsSelectedPlanned => SelectedRow?.Item is { RunCount: 0 };
    public bool IsSelectedRunning => SelectedRow?.Item?.State == Galley.Core.Runs.TicketState.Running;
    public bool IsSelectedFinished => SelectedRow?.Item is { RunCount: > 0 } && !IsSelectedRunning;

    public string SelectedIntentScore => SelectedRow?.IntentScore is { } score && score != "–" ? score : "not reviewed";
    public string SendBackLabel => $"Send back · round {(SelectedRow?.Item?.LatestRun?.Round ?? 1) + 1}";

    /// <summary>The expanded row's CHECKS: the project's check, the reviewer, overlaps and the run.</summary>
    public IReadOnlyList<CheckRowViewModel> SelectedChecks
    {
        get
        {
            if (SelectedRow?.Item?.LatestRun is not { } run)
            {
                return [];
            }

            var rows = new List<CheckRowViewModel>();
            if (run.Check is { } check)
            {
                rows.Add(new(check.Command, check.Passed ? "passed" : check.TimedOut ? "timed out" : "FAILED", !check.Passed));
            }

            rows.Add(run.Review switch
            {
                { Error: null } r => new("review", $"{r.Intent.Count(v => v.Status == Galley.Core.Events.IntentStatus.Met)}/{r.Intent.Count} met · {r.Findings.Count} finding{(r.Findings.Count == 1 ? "" : "s")}", r.Findings.Count > 0),
                { Error: { } e } => new("review", "not done", true),
                null => new("review", "–", false),
            });
            var overlaps = CurrentOverlaps?.Of(SelectedRow.TicketId).Count(o => o.Conflicts) ?? 0;
            if (overlaps > 0)
            {
                rows.Add(new("overlaps", $"conflicts with {overlaps}", true));
            }

            rows.Add(new("round", run.Round.ToString(System.Globalization.CultureInfo.InvariantCulture), false));
            rows.Add(new("refused tools", run.ToolRefusals.ToString(System.Globalization.CultureInfo.InvariantCulture), run.ToolRefusals > 0));
            return rows;
        }
    }

    [RelayCommand]
    private void ExpandRow(PlanRowViewModel? row)
    {
        if (row is { IsTicket: true })
        {
            SelectedRow = row;
        }
    }

    /// <summary>New tickets are drafted with the Assistant (it writes the intent with you).</summary>
    [RelayCommand]
    private void NewTicket()
    {
        IsAssistantOpen = true;
        AssistantInput = SelectedProject is null ? "Draft a ticket: " : $"Draft a ticket for {SelectedProject.Name}: ";
    }

    /// <summary>Redirecting a running agent goes through the Assistant, as in the prototype.</summary>
    [RelayCommand]
    private void RedirectRun()
    {
        IsAssistantOpen = true;
        AssistantInput = SelectedRow?.Item is { } item ? $"Redirect {item.TicketId}: " : "";
    }

    private void SyncExpanded()
    {
        foreach (var row in SelectedProject?.Rows ?? [])
        {
            row.SetExpanded(row == SelectedRow);
        }

        foreach (var name in (string[])[nameof(StepLines), nameof(OutputLines), nameof(IsSelectedPlanned), nameof(IsSelectedRunning), nameof(IsSelectedFinished),
                     nameof(SelectedIntentScore), nameof(SendBackLabel), nameof(SelectedChecks)])
        {
            OnPropertyChanged(name);
        }
    }
}

/// <summary>One line in the expanded row's CHECKS.</summary>
public sealed record CheckRowViewModel(string Key, string Value, bool IsBad);
