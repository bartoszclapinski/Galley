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
        { Accepted: true } d => $"Accepted · {d.Outcome}",
        { Note: { Length: > 0 } note } => $"Rejected · {note}",
        _ => "Rejected",
    };

    /// <summary>What accepting does, so the button says it.</summary>
    public string AcceptLabel => Proposal.Layer switch
    {
        ProposalLayer.Instructions => "Accept → ticket",
        ProposalLayer.Settings => "Apply setting",
        _ => "Accept",
    };
}

/// <summary>The project's retro: run one, read its causes and proposals, accept or reject each.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly RetroProjection _retros = new();
    private RetroActions? _retroActions;

    private RetroActions RetroActions => _retroActions ??= new RetroActions(_eventLog, _configPath);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTicket))]
    public partial bool IsRetroOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetroModelPlaceholder))]
    public partial string RetroAgent { get; set; } = AgentNames.ClaudeCode;

    [ObservableProperty] public partial string RetroModel { get; set; } = "";
    [ObservableProperty] public partial string RetroBudget { get; set; } = "2.00";

    public string RetroModelPlaceholder => DefaultRetroModel(RetroAgent);

    public ObservableCollection<CauseGroupViewModel> RetroCauses { get; } = [];
    public ObservableCollection<ProposalViewModel> RetroProposals { get; } = [];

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
        IsRetroOpen = true;
        RefreshRetro();
    }

    [RelayCommand]
    private void CloseRetro() => IsRetroOpen = false;

    [RelayCommand]
    private void StartRetro()
    {
        RefreshRetro();
        if (!CanStartRetro || SelectedProject is not { } project || !TryParseBudget(RetroBudget, out var budget))
        {
            return;
        }

        _launcher.StartRetro(
            new RetroLaunchRequest
            {
                ProjectPath = project.Path,
                Agent = RetroAgent,
                Model = string.IsNullOrWhiteSpace(RetroModel) ? DefaultRetroModel(RetroAgent) : RetroModel.Trim(),
                BudgetUsd = budget,
            },
            reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
        StatusText = $"Retro of {project.Name} is starting…";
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

    [RelayCommand]
    private Task RejectProposal(ProposalViewModel? proposal) => proposal is null ? Task.CompletedTask : RunActionAsync(async () =>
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
        var running = latest is { IsRunning: true } && HostProcess.IsAlive(latest.Started.HostProcessId, latest.StartedAt);
        IsRetroRunning = running;

        var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)).ToList();
        var fresh = RetroEvidence.RunsSince(runs, _retros.LastFinished(project.Path)).Count;
        RetroMaterial = fresh == 0 ? "No finished runs since the last retro." : $"{fresh} finished run{(fresh == 1 ? "" : "s")} since the last retro.";
        RetroBlockedReason = running ? "A retro is running."
            : fresh == 0 ? "Nothing new to look at."
            : !project.IsRegistered ? "Add this repository as a project first."
            : !TryParseBudget(RetroBudget, out _) ? "Budget must be a positive amount in USD."
            : AgentNames.ReportsCost(RetroAgent) && _costTodayUsd >= _config.DailyBudgetUsd ? "Today's budget is used up."
            : null;

        var key = latest is null ? null : $"{latest.RetroId}|{latest.Finished?.OccurredAt}|{latest.Decisions.Count}|{running}";
        if (key == _retroKey)
        {
            return;
        }

        _retroKey = key;
        RetroCauses.Clear();
        RetroProposals.Clear();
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

    /// <summary>A retro judges the whole process, so it gets a strong model, like the reviewer.</summary>
    private static string DefaultRetroModel(string agent) => agent == AgentNames.Cursor ? IntentReview.CursorDefaultReviewer : "opus";

    internal static string Snake(FailureCauseKind kind) =>
        string.Concat(kind.ToString().Select((ch, i) => char.IsUpper(ch) && i > 0 ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
}
