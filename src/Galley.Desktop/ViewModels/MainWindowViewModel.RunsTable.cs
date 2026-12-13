using Galley.Core.Runs;
using Galley.Core.Tickets;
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
        get => SelectedRow?.Item?.LatestRun is { } run ? ChecksOf(run, latest: true) : [];
    }

    /// <summary>The checks of the run on the run detail screen (its own check and review, not the latest run's).</summary>
    public IReadOnlyList<CheckRowViewModel> RunDetailChecks => SelectedRun?.Summary is { } run ? ChecksOf(run, run.RunId == SelectedRow?.Item?.LatestRun?.RunId) : [];

    public IReadOnlyList<IntentLineViewModel> RunDetailIntent => IntentLineViewModel.Of(SelectedRow?.Item, SelectedRun?.Summary);

    /// <param name="latest">Overlaps and protected files are known for the ticket's latest state only.</param>
    private IReadOnlyList<CheckRowViewModel> ChecksOf(RunSummary run, bool latest)
    {
        {
            var rows = new List<CheckRowViewModel>();
            if (run.Check is { } check)
            {
                rows.Add(new(check.Command, check.Passed ? "passed" : check.TimedOut ? "timed out" : "FAILED", !check.Passed));
            }

            rows.Add(run.Review switch
            {
                { Error: null } r => new("review", $"{r.Intent.Count(v => v.Status == Galley.Core.Events.IntentStatus.Met)}/{r.Intent.Count} met · {run.OpenFindings.Count} finding{(run.OpenFindings.Count == 1 ? "" : "s")}{(run.DismissedFindings.Count > 0 ? $" · {run.DismissedFindings.Count} dismissed" : "")}{(r.Notes.Count > 0 ? $" · {r.Notes.Count} note{(r.Notes.Count == 1 ? "" : "s")}" : "")}", run.OpenFindings.Count > 0),
                { Error: { } e } => new("review", "not done", true),
                null => new("review", "–", false),
            });
            var overlaps = latest ? CurrentOverlaps?.Of(run.TicketId).Count(o => o.Conflicts) ?? 0 : 0;
            if (overlaps > 0)
            {
                rows.Add(new("overlaps", $"conflicts with {overlaps}", true));
            }

            if (latest && HasProtectedChanges)
            {
                rows.Add(new("protected files", $"{ProtectedChanges.Count} changed", true));
            }

            rows.Add(new("round", run.Round.ToString(System.Globalization.CultureInfo.InvariantCulture), false));
            rows.Add(new("refused tools", run.ToolRefusals.ToString(System.Globalization.CultureInfo.InvariantCulture), run.ToolRefusals > 0));
            return rows;
        }
    }

    /// <summary>The open retro proposal or Assistant request in NEEDS ME; while one is open, the ticket's panel is closed.</summary>
    private string? _expandedWaitingKey;

    /// <summary>The owner closed the selected ticket's panel: it stays selected, and nothing is open until he clicks a row.</summary>
    private bool _ticketCollapsed;

    [RelayCommand]
    private void ExpandRow(PlanRowViewModel? row)
    {
        CancelConfirm(); // a question belongs to the panel it was asked in: opening another one withdraws it
        if (row is { IsWaitingRow: true })
        {
            _expandedWaitingKey = _expandedWaitingKey == row.Key ? null : row.Key;
            _ticketCollapsed = _expandedWaitingKey is null; // closing it leaves everything closed
            SyncExpanded();
        }
        else if (row is { IsTicket: true })
        {
            // A click on the open ticket closes it; on any other row it opens that one.
            _ticketCollapsed = row.IsExpanded;
            _expandedWaitingKey = null;
            if (SelectedRow == row)
            {
                SyncExpanded();
            }

            SelectedRow = row;
        }
    }

    [RelayCommand]
    private void ToggleGroup(PlanRowViewModel? row)
    {
        if (row is { IsHeader: true })
        {
            SelectedProject?.ToggleGroup(row);
        }
    }

    /// <summary>Retro proposals still to decide (latest retro only) and pending Assistant requests about the project.</summary>
    private List<PlanRowViewModel> WaitingRows(ProjectViewModel project)
    {
        var rows = new List<PlanRowViewModel>();
        if (PlanRow(project) is { } plan)
        {
            rows.Add(plan); // a whole plan waiting: first
        }

        if (_retros.Latest(project.Path) is { Finished: { Error: null } finished } retro)
        {
            rows.AddRange(finished.Proposals.Where(p => !retro.Decisions.ContainsKey(p.Id))
                .Select(p => PlanRowViewModel.ForProposal(new ProposalViewModel(retro, p, null), project.Name)));
        }

        rows.AddRange(_assistant.Conversations
            .SelectMany(c => c.Requests)
            .Where(r => r.IsPending && r.Request.Project is { } path && Galley.Core.Projects.ProjectPaths.Same(path, project.Path))
            .OrderBy(r => r.Request.OccurredAt)
            .Select(r => PlanRowViewModel.ForRequest(new AssistantRequestViewModel(r), project.Name)));
        return rows;
    }

    /// <summary>Answering a request in words: the Assistant panel opens on its conversation.</summary>
    [RelayCommand]
    private void AnswerInAssistant(PlanRowViewModel? row)
    {
        if (row?.Request is not { } request)
        {
            return;
        }

        IsAssistantOpen = true;
        ConversationId = request.State.Request.RunId;
        RefreshAssistant();
    }

    /// <summary>New tickets are drafted with the Assistant (it writes the intent with you).</summary>
    [RelayCommand]
    private void NewTicket()
    {
        IsAssistantOpen = true;
        AssistantInput = SelectedProject is null ? "Draft a ticket: " : $"Draft a ticket for {SelectedProject.Name}: ";
    }

    /// <summary>The project's map for agents is written by the Assistant from the code, and saved when the owner approves it.</summary>
    [RelayCommand]
    private void LearnProject()
    {
        if (SelectedProject is not { } project)
        {
            return;
        }

        IsAssistantOpen = true;
        AssistantInput = ProjectMap.Exists(project.Path)
            ? $"Read the map of {project.Name} ({ProjectMap.RelativePath}), compare it with the code as it is now, and propose an updated map."
            : $"Learn {project.Name}: read its code and propose a map of the project for the agents.";
    }

    /// <summary>A new project starts with the Assistant: it reads the brief and designs, asks, then plans the skeleton first.</summary>
    [RelayCommand]
    private void StartProject()
    {
        if (SelectedProject is not { } project)
        {
            return;
        }

        IsAssistantOpen = true; // first: opening the panel goes back to the latest conversation
        NewConversation(); // a new project gets a conversation of its own, not the history of another
        AssistantInput = $"Start {project.Name}: read what is in its folder (brief, docs, designs), ask me what is unclear, "
            + "then propose a plan whose first ticket is the project's skeleton.";
    }

    public string MapButtonText => SelectedProject is { } project && ProjectMap.Exists(project.Path) ? "Update map" : "Learn project";

    public string MapButtonTip => SelectedProject is { } project && ProjectMap.Exists(project.Path)
        ? $"The agents of this project get its map ({ProjectMap.RelativePath}) with every ticket. Ask the Assistant to compare it with the code and propose an update."
        : "Ask the Assistant to read the code and propose a map of the project (layout, how to build and test, conventions). Once you approve it, every agent gets it with its ticket.";

    /// <summary>Redirecting a running agent goes through the Assistant, as in the prototype.</summary>
    [RelayCommand]
    private void RedirectRun()
    {
        IsAssistantOpen = true;
        AssistantInput = SelectedRow?.Item is { } item ? $"Redirect {item.TicketId}: " : "";
    }

    private void SyncExpanded()
    {
        if (_expandedWaitingKey is not null && SelectedProject?.Rows.Any(r => r.Key == _expandedWaitingKey) != true)
        {
            _expandedWaitingKey = null; // decided, or another project: back to the selected ticket
        }

        foreach (var row in SelectedProject?.Rows ?? [])
        {
            row.SetExpanded(_expandedWaitingKey is null ? row == SelectedRow && !_ticketCollapsed : row.Key == _expandedWaitingKey);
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
