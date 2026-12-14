using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Retro;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>Failures of one cause, e.g. "missing_context ×3", with what went wrong in each.</summary>
public sealed record CauseGroupViewModel(string Name, int Count, IReadOnlyList<string> Notes)
{
    public string Header => $"{Name} ×{Count}";
    public string NotesText => string.Join(Environment.NewLine, Notes);
}

/// <summary>A retro proposal and, once decided, what happened to it.</summary>
public sealed record ProposalViewModel(RetroSummary Retro, RetroProposal Proposal, RetroDecided? Decision)
{
    public string Id => Proposal.Id;
    public string Title => Proposal.Title;
    public string LayerText => Proposal.Layer.ToString().ToLowerInvariant();
    public string CauseText => Proposal.Cause is { } cause ? MainWindowViewModel.Snake(cause) : "";
    public string Change => Proposal.Change;
    public bool HasSetting => Proposal.Setting is not null;
    public string SettingText => Proposal.Setting is { } s ? $"{s.Op} {s.Key} {s.Value}" : "";
    public string Evidence => $"Evidence: {string.Join(", ", Proposal.Evidence)}{(Proposal.WeakEvidence ? " (fewer than two runs)" : "")}";
    public string ExpectedEffect => $"Expected: {Proposal.ExpectedEffect}";
    public bool IsOpen => Decision is null;
    public bool IsDecided => Decision is not null;
    public string StatusText => Decision switch
    {
        null => "",
        { Accepted: true, DecidedBy: "galley" } d => $"Applied by the lab review · {d.Outcome}{(IsUndone ? " · taken back" : "")}",
        { Accepted: true } d => $"Accepted · {d.Outcome}{(IsUndone ? " · taken back" : "")}",
        { Note: { Length: > 0 } note } => $"Rejected · {note}",
        _ => "Rejected",
    };

    public bool IsUndone => Retro.Undone.Contains(Proposal.Id);

    /// <summary>An accepted change of the agent or model that was not taken back yet: Undo sets what it was before.</summary>
    public bool CanUndo => Decision is { Accepted: true, Undo: not null } && !IsUndone;

    public string UndoLabel => Decision?.Undo is { } undo ? $"Undo: {undo.Key} back to {(undo.Value.Length == 0 ? "the default" : undo.Value)}" : "";

    /// <summary>The expanded row's heading (prototype: CHANGE TO recipes/…).</summary>
    public string ChangeTarget => Proposal.Layer switch
    {
        ProposalLayer.Instructions => "CHANGE TO .galley/instructions.md",
        ProposalLayer.Settings => "CHANGE TO projects.json",
        _ => "CHANGE TO THE PROCESS",
    };

    /// <summary>The change as lines: added instructions in green, a setting as + or −, a process change as text.</summary>
    public IReadOnlyList<DiffLineViewModel> ChangeLines => Proposal switch
    {
        { Layer: ProposalLayer.Settings, Setting: { } s } => [new(s.Op == "remove" ? $"- {s.Key}: {s.Value}" : $"+ {s.Key}: {s.Value}", s.Op == "remove" ? DiffLineKind.Removed : DiffLineKind.Added)],
        { Layer: ProposalLayer.Instructions } => Lines(Proposal.Change).Select(l => new DiffLineViewModel("+ " + l, DiffLineKind.Added)).ToList(),
        _ => Lines(Proposal.Change).Select(l => new DiffLineViewModel(l, DiffLineKind.Context)).ToList(),
    };

    private static IEnumerable<string> Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    /// <summary>Why: the cause it addresses and the effect it should have.</summary>
    public string Reason => string.Join(" ", new[]
    {
        Proposal.Cause is { } cause ? $"Addresses {MainWindowViewModel.Snake(cause)}." : null,
        Proposal.Layer == ProposalLayer.Settings ? Proposal.Change : null,
        Proposal.ExpectedEffect is { Length: > 0 } effect ? "Expected: " + effect : null,
        Proposal.WeakEvidence ? "Backed by fewer than two runs." : null,
    }.Where(x => x is not null));

    /// <summary>The runs behind it (prototype: EVIDENCE cards): the ticket and what went wrong there.</summary>
    public IReadOnlyList<EvidenceViewModel> EvidenceCards => Proposal.Evidence.Select(runId =>
    {
        var causes = Retro.Finished?.Causes.Where(c => c.RunId == runId).ToList() ?? [];
        var ticket = causes.FirstOrDefault()?.TicketId;
        return new EvidenceViewModel(
            ticket ?? runId,
            string.Join(", ", causes.Select(c => MainWindowViewModel.Snake(c.Cause)).Distinct()),
            string.Join(" ", causes.Select(c => c.Note).Where(n => !string.IsNullOrWhiteSpace(n))));
    }).ToList();

    /// <summary>What accepting does, so the button says it.</summary>
    public string AcceptLabel => Proposal.Layer switch
    {
        ProposalLayer.Instructions => "Accept → ticket",
        ProposalLayer.Settings => "Apply setting",
        _ => "Accept",
    };
}

/// <summary>A row on the Retro screen (concept 3d): ID · From · Changes · Proposal · Evidence · Expected effect · Status.</summary>
public sealed partial class RetroRowViewModel(ProposalViewModel proposal) : ObservableObject
{
    public ProposalViewModel Proposal { get; } = proposal;
    public string Key => $"{Proposal.Retro.RetroId}:{Proposal.Id}";
    public string Id => Proposal.Id;
    public string From => Proposal.Retro.Finished?.Model ?? Proposal.Retro.Started.Agent;

    public string Changes => Proposal.Proposal switch
    {
        { Setting: { } s } => $"{Proposal.LayerText} · {s.Key}",
        { Cause: { } cause } => $"{Proposal.LayerText} · {MainWindowViewModel.Snake(cause)}",
        _ => Proposal.LayerText,
    };

    public string Title => Proposal.Title;
    public string EvidenceText => $"{Proposal.Proposal.Evidence.Count} run{(Proposal.Proposal.Evidence.Count == 1 ? "" : "s")}";
    public string Effect => Proposal.Proposal.ExpectedEffect ?? "—";
    public string Status => Proposal.Decision switch
    {
        null => "pending",
        { Accepted: true } => "accepted",
        _ => "rejected",
    };

    public bool IsAccepted => Proposal.Decision is { Accepted: true };
    public string Outcome => Proposal.StatusText;

    [ObservableProperty] public partial bool IsExpanded { get; set; }
}

/// <summary>A run behind a proposal: which ticket, and what went wrong.</summary>
public sealed record EvidenceViewModel(string Title, string Cause, string Note)
{
    public bool HasNote => Note.Length > 0;
}

/// <summary>The project's retro: run one, read its causes and proposals, accept or reject each.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly RetroProjection _retros = new();
    private RetroActions? _retroActions;

    private RetroActions RetroActions => _retroActions ??= new RetroActions(_eventLog, _configPath);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetroModelPlaceholder))]
    public partial string RetroAgent { get; set; } = AgentNames.ClaudeCode;

    [ObservableProperty] public partial string RetroModel { get; set; } = "";
    [ObservableProperty] public partial string RetroBudget { get; set; } = "2.00";

    public string RetroModelPlaceholder => DefaultRetroModel(RetroAgent);

    public ObservableCollection<CauseGroupViewModel> RetroCauses { get; } = [];
    public ObservableCollection<ProposalViewModel> RetroProposals { get; } = [];

    /// <summary>The Retro screen (concept 3d): the latest retro's open proposals, then those decided lately.</summary>
    public ObservableCollection<RetroRowViewModel> PendingRetroRows { get; } = [];
    public ObservableCollection<RetroRowViewModel> DecidedRetroRows { get; } = [];

    private string? _expandedRetroKey;

    [RelayCommand]
    private void ExpandRetroRow(RetroRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        CancelConfirm(); // a question about one proposal must not stay open under another
        _expandedRetroKey = _expandedRetroKey == row.Key ? null : row.Key;
        foreach (var r in PendingRetroRows.Concat(DecidedRetroRows))
        {
            r.IsExpanded = r.Key == _expandedRetroKey;
        }
    }

    private void RebuildRetroRows(ProjectViewModel project, RetroSummary? latest)
    {
        PendingRetroRows.Clear();
        DecidedRetroRows.Clear();
        if (latest is { Finished: { Error: null } finished })
        {
            foreach (var proposal in finished.Proposals.Where(p => !latest.Decisions.ContainsKey(p.Id)))
            {
                PendingRetroRows.Add(new RetroRowViewModel(new ProposalViewModel(latest, proposal, null)));
            }
        }

        var decided = _retros.Retros
            .Where(r => Galley.Core.Projects.ProjectPaths.Same(r.ProjectPath, project.Path) && r.Finished is not null)
            .SelectMany(r => r.Finished!.Proposals.Where(p => r.Decisions.ContainsKey(p.Id)).Select(p => new ProposalViewModel(r, p, r.Decisions[p.Id])))
            .OrderByDescending(p => p.Decision!.OccurredAt)
            .Take(20);
        foreach (var proposal in decided)
        {
            DecidedRetroRows.Add(new RetroRowViewModel(proposal));
        }

        if (PendingRetroRows.Concat(DecidedRetroRows).FirstOrDefault(r => r.Key == _expandedRetroKey) is { } open)
        {
            open.IsExpanded = true;
        }
        else if (PendingRetroRows.FirstOrDefault() is { } first)
        {
            _expandedRetroKey = first.Key; // as in the concept: the first open proposal is shown expanded
            first.IsExpanded = true;
        }

        OnPropertyChanged(nameof(HasDecidedRetroRows));
        OnPropertyChanged(nameof(HasNoPendingRetroRows));
    }

    public bool HasDecidedRetroRows => DecidedRetroRows.Count > 0;
    public bool HasNoPendingRetroRows => PendingRetroRows.Count == 0;

    [ObservableProperty] public partial string RetroHeader { get; set; } = "";
    [ObservableProperty] public partial string RetroSummaryText { get; set; } = "";
    [ObservableProperty] public partial string RetroMaterial { get; set; } = "";
    [ObservableProperty] public partial bool IsRetroRunning { get; set; }
    [ObservableProperty] public partial bool HasRetro { get; set; }
    [ObservableProperty] public partial string? RetroBlockedReason { get; set; }

    public bool CanStartRetro => RetroBlockedReason is null;

    partial void OnRetroBlockedReasonChanged(string? value) => OnPropertyChanged(nameof(CanStartRetro));

    private string? _retroKey;

    [RelayCommand]
    private void OpenRetro()
    {
        ShowRuns();
        Screen = ProjectScreen.Retro;
        RefreshRetro();
    }

    [RelayCommand]
    private void CloseRetro() => Screen = ProjectScreen.Runs;

    [RelayCommand]
    private async Task StartRetro()
    {
        RefreshRetro();
        if (!CanStartRetro || SelectedProject is not { } project || RetroBudgetToLaunch is not { } budget)
        {
            return;
        }

        try
        {
            var request = new RetroLaunchRequest
            {
                ProjectPath = project.Path,
                Agent = RetroAgent,
                Model = string.IsNullOrWhiteSpace(RetroModel) ? DefaultRetroModel(RetroAgent) : RetroModel.Trim(),
                BudgetUsd = budget,
            };
            var open = budget == 0; // 0 = no amount of its own: what is left of the day
            var planned = open ? 0 : DailyBudget.Planned(budget, RetroAgent, null);
            if (BudgetRefusal(planned) is { } hold)
            {
                await HoldAsync(project, "retro", null, $"Retro of {project.Name}", request.Arguments, planned, openBudget: open, hold);
                return;
            }

            Launch(() => _launcher.StartRetro(request, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason)));
            StatusText = $"Retro of {project.Name} is starting…";
        }
        catch (InvalidOperationException e)
        {
            StatusText = e.Message;
        }
    }

    /// <summary>Accepting a settings change edits projects.json, so it asks first; the others only create a ticket or a note.</summary>
    [RelayCommand]
    private Task AcceptProposal(ProposalViewModel? proposal) => proposal is null ? Task.CompletedTask : RequestAsync(
        proposal.Proposal.Layer == ProposalLayer.Settings,
        () => $"Change the project's settings: {proposal.SettingText}?",
        async () =>
        {
            var outcome = await RetroActions.AcceptAsync(proposal.Retro, proposal.Proposal);
            _lastBacklogLoad = DateTimeOffset.MinValue; // a new ticket or new settings: reload them
            StatusText = $"{proposal.Id}: {outcome}";
        },
        needsTicket: false);

    /// <summary>Takes back a change of the agent or model a retro made (whoever accepted it): one click, no question, it only restores.</summary>
    [RelayCommand]
    private Task UndoProposal(ProposalViewModel? proposal) => proposal is not { CanUndo: true } || IsBusy ? Task.CompletedTask : RunActionAsync(async () =>
    {
        try
        {
            var outcome = await RetroActions.UndoAsync(proposal.Retro, proposal.Proposal);
            _lastBacklogLoad = DateTimeOffset.MinValue; // the settings changed: read them again
            StatusText = $"{proposal.Id} taken back: {outcome}";
        }
        catch (InvalidOperationException e)
        {
            StatusText = $"{proposal.Id} was not taken back: {e.Message}";
        }
    });

    [RelayCommand]
    private Task RejectProposal(ProposalViewModel? proposal) => proposal is null || IsBusy ? Task.CompletedTask : RunActionAsync(async () =>
    {
        await RetroActions.RejectAsync(proposal.Retro, proposal.Proposal, note: null);
        StatusText = $"{proposal.Id}: rejected.";
    });

    private void RefreshRetro()
    {
        if (SelectedProject is not { } project)
        {
            return;
        }

        var latest = _retros.Latest(project.Path);
        var running = latest is { IsRunning: true } && _isProcessAlive(latest.Started.HostProcessId, latest.StartedAt);
        IsRetroRunning = running;

        var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)).ToList();
        var fresh = RetroEvidence.RunsSince(runs, _retros.LastFinished(project.Path)).Count;
        RetroMaterial = fresh == 0 ? "No finished runs since the last retro." : $"{fresh} finished run{(fresh == 1 ? "" : "s")} since the last retro.";
        RetroBlockedReason = running ? "A retro is running."
            : fresh == 0 ? "Nothing new to look at."
            : !project.IsRegistered ? "Add this repository as a project first."
            : RetroBudgetToLaunch is null ? "Budget must be an amount in USD, or 0 for no limit."
            : null; // today's budget does not block: a retro it does not cover waits

        var key = latest is null ? null : $"{project.Path}|{latest.RetroId}|{latest.Finished?.OccurredAt}|{_retros.Retros.Sum(r => r.Decisions.Count + r.Undone.Count)}|{running}";
        if (key == _retroKey)
        {
            return;
        }

        _retroKey = key;
        RetroCauses.Clear();
        RetroProposals.Clear();
        RebuildRetroRows(project, latest);
        HasRetro = latest is not null;
        if (latest is null)
        {
            RetroHeader = "No retro yet.";
            RetroSummaryText = "";
            return;
        }

        var when = latest.StartedAt.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
        switch (latest.Finished)
        {
            case null:
                RetroHeader = running ? $"Retro running since {when} ({latest.Started.Model ?? latest.Started.Agent}, {latest.Started.RunIds.Count} runs)…"
                    : $"The retro started {when} was interrupted.";
                RetroSummaryText = "";
                return;
            case { Error: { } error }:
                RetroHeader = $"Retro {when} failed";
                RetroSummaryText = error;
                return;
            case var finished:
                var cost = finished.CostUsd is { } c ? Money(c) : $"{finished.Tokens:N0} tokens";
                RetroHeader = $"Retro {when} · {finished.Model ?? finished.Agent} · {latest.Started.RunIds.Count} runs · {cost}";
                RetroSummaryText = finished.Summary ?? "";
                foreach (var group in finished.Causes.GroupBy(c => c.Cause).OrderByDescending(g => g.Count()))
                {
                    RetroCauses.Add(new CauseGroupViewModel(Snake(group.Key), group.Count(), group.Select(c => $"{c.TicketId}: {c.Note}").ToList()));
                }

                foreach (var proposal in finished.Proposals)
                {
                    RetroProposals.Add(new ProposalViewModel(latest, proposal, latest.Decisions.GetValueOrDefault(proposal.Id)));
                }

                break;
        }
    }

    partial void OnRetroAgentChanged(string value) => RefreshRetro();
    partial void OnRetroBudgetChanged(string value) => RefreshRetro();

    /// <summary>The retro's budget as typed: an amount, 0 for none of its own (what is left of the day), null when unusable.</summary>
    private decimal? RetroBudgetToLaunch => TryParseBudget(RetroBudget, out var budget) ? budget : IsZero(RetroBudget) ? 0 : null;

    /// <summary>A retro judges the whole process, so it gets a strong model, like the reviewer.</summary>
    private static string DefaultRetroModel(string agent) => agent == AgentNames.Cursor ? IntentReview.CursorDefaultReviewer : "opus";

    internal static string Snake(FailureCauseKind kind) =>
        string.Concat(kind.ToString().Select((ch, i) => char.IsUpper(ch) && i > 0 ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
}
