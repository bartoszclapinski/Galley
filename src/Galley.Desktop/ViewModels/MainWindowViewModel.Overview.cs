using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>The screens of one project in the top bar.</summary>
public enum ProjectScreen
{
    Runs,
    Workflow,
    Agents,
    Retro,
    Usage,
    RunDetail,
}

/// <summary>One line in "Recent" on All projects.</summary>
public sealed record FeedItemViewModel(string Time, string Text);

/// <summary>
/// The top bar and the All projects screen, as in the prototype: Projects / project / Runs / Workflow,
/// the four tiles, the project cards, "Needs you" across projects and "Recent".
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const int FeedLength = 8;

    /// <summary>The project in the top bar's picker (kept while "All projects" is shown).</summary>
    [ObservableProperty] public partial ProjectViewModel? ProjectPick { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProjectView), nameof(IsWorkflow), nameof(IsRetroScreen), nameof(IsRunDetail), nameof(IsAgentsScreen), nameof(IsUsageScreen))]
    public partial ProjectScreen Screen { get; set; }

    public bool IsWorkflow => SelectedProject is not null && Screen == ProjectScreen.Workflow;
    public bool IsRetroScreen => SelectedProject is not null && Screen == ProjectScreen.Retro;

    public ObservableCollection<FeedItemViewModel> Recent { get; } = [];

    public string TodayText => _now().ToLocalTime().ToString("ddd d MMM", CultureInfo.InvariantCulture) + " · one crew, shared limits";

    /// <summary>What the Assistant looks at: the selected ticket, the project, or all projects.</summary>
    public string AssistantContext => SelectedProject is null ? "all projects"
        : SelectedRow?.Item is { } item && IsProjectView ? $"{SelectedProject.Name} · {item.TicketId}"
        : SelectedProject.Name;

    /// <summary>Quick questions under the Assistant's input (prototype: chips).</summary>
    public IReadOnlyList<string> AssistantSuggestions { get; } = ["What needs me?", "Status", "What failed today?", "Which tickets overlap?", "Limits?"];

    /// <summary>Sends a quick question; for the selected ticket it says which one.</summary>
    [RelayCommand]
    private void AskSuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsAssistantThinking)
        {
            return;
        }

        AssistantInput = SelectedProject is null ? text : $"{text} (I am looking at {AssistantContext}.)";
        SendToAssistant();
    }

    [RelayCommand]
    private void ShowRuns()
    {
        Screen = ProjectScreen.Runs;
        SelectedProject ??= ProjectPick ?? Projects.FirstOrDefault(p => p.IsRegistered) ?? Projects.FirstOrDefault();
    }

    [RelayCommand]
    private void ShowWorkflow()
    {
        ShowRuns();
        Screen = ProjectScreen.Workflow;
    }

    private bool _pickingQuietly;

    partial void OnProjectPickChanged(ProjectViewModel? value)
    {
        if (!_pickingQuietly && value is not null && value != SelectedProject)
        {
            SelectedProject = value;
        }
    }

    // ── Tiles ──────────────────────────────────────────────────────────────────

    public int AgentsWorking => _projection.Runs.Count(r => r.Status == RunStatus.Running && _isHostAlive(r));
    public int ProjectsWorking => Projects.Count(p => p.Running > 0);
    public int NeedsYouTotal => Projects.Sum(p => p.NeedsYou);
    public string BudgetText => $"of {Money(_config.DailyBudgetUsd)} daily budget";

    public string LimitTile => _projection.Limits.TryGetValue("claude-code", out var limits) && limits.Windows.FirstOrDefault() is { } w
        ? Percent(w.Utilization)
        : "–";

    public string LimitTileText => _projection.Limits.TryGetValue("claude-code", out var limits) && limits.Windows.Count > 0
        ? "claude · " + string.Join(" · ", limits.Windows.Select(w => $"{Window(w.Name)} {Percent(w.Utilization)}"
            + (w.ResetsAt is { } at ? $" resets {at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}" : "")))
        : "no usage reported yet";

    private static string Percent(double share) => (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private static string Window(string name) => name switch { "five_hour" => "5h", "seven_day" => "7d", var other => other };

    private void NotifyOverview()
    {
        foreach (var name in (string[])[nameof(AgentsWorking), nameof(ProjectsWorking), nameof(NeedsYouTotal), nameof(BudgetText), nameof(LimitTile), nameof(LimitTileText), nameof(TodayText), nameof(AssistantContext)])
        {
            OnPropertyChanged(name);
        }

        SyncExpanded();
        if (IsWorkflow && Stages.Count == 0)
        {
            RefreshWorkflow();
        }

        foreach (var name in (string[])[nameof(FlowRunning), nameof(FlowNeedsYou), nameof(FlowProposals)])
        {
            OnPropertyChanged(name);
        }

        foreach (var name in Array.Empty<string>())
        {
            OnPropertyChanged(name);
        }
    }

    // ── Recent ─────────────────────────────────────────────────────────────────

    /// <summary>Notable events across projects, newest first.</summary>
    private void AddToFeed(StoredEvent stored)
    {
        var e = stored.Event;
        var run = _projection.Find(e.RunId);
        var ticket = run?.TicketId ?? "";
        var text = e switch
        {
            RunStarted s when s.EvaluationId is null => $"{s.TicketId} started on {s.Agent}{(s.Model is null ? "" : " · " + s.Model)}",
            RunFinished { Outcome: RunOutcome.Completed } when run?.EvaluationId is null => $"{ticket} finished",
            RunFinished f when run?.EvaluationId is null => $"{ticket} {f.Outcome.ToString().ToLowerInvariant()}",
            ReviewFinished { Error: null } r => $"Reviewer: {ticket} {r.Intent.Count(v => v.Status == IntentStatus.Met)}/{r.Intent.Count} intent met",
            CheckFinished { Passed: false } c => $"{ticket}: check failed ({c.Command})",
            PullRequestOpened pr => $"{ticket}: pull request #{pr.Number} opened",
            TicketDecided d => $"{d.TicketId} {d.Decision switch { TicketDecision.Merged => "merged", TicketDecision.Dropped => "dropped", _ => "sent back" }}",
            RetroFinished { Error: null } r => $"Retro: {r.Proposals.Count} proposal(s)",
            AssistantRequested a => $"Assistant asks: {a.Summary}",
            _ => null,
        };
        if (text is null)
        {
            return;
        }

        Recent.Insert(0, new FeedItemViewModel(e.OccurredAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), text));
        while (Recent.Count > FeedLength)
        {
            Recent.RemoveAt(Recent.Count - 1);
        }
    }
}
