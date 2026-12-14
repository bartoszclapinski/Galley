using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// A row in a project's plan: a group header, a ticket, or something else waiting for the owner in NEEDS ME
/// (prototype: a Debrief proposal or a question): a retro proposal or a request of the Assistant.
/// </summary>
public sealed class PlanRowViewModel : ObservableObject
{
    private PlanRowViewModel(string key, string? header, PlanItem? item, string projectName)
    {
        Key = key;
        Header = header;
        Item = item;
        ProjectName = projectName;
    }

    /// <param name="key">The row's key ("header:" + the group's title): it must stay the same from refresh to refresh.</param>
    public static PlanRowViewModel ForHeader(string key, string header) => new(key, header, null, "");

    public static PlanRowViewModel ForTicket(PlanItem item, string projectName) =>
        new("ticket:" + item.TicketId, null, item, projectName);

    public static PlanRowViewModel ForProposal(ProposalViewModel proposal, string projectName) =>
        new($"proposal:{proposal.Retro.RetroId}:{proposal.Id}", null, null, projectName) { Proposal = proposal };

    public static PlanRowViewModel ForRequest(AssistantRequestViewModel request, string projectName) =>
        new("request:" + request.State.Request.RequestId, null, null, projectName) { Request = request };

    public static PlanRowViewModel ForPlan(PlanProposalViewModel plan, string projectName) =>
        new("plan:" + plan.PlanId, null, null, projectName) { PlanProposal = plan };

    /// <summary>A plan the Assistant proposed, waiting for the owner's approval.</summary>
    public PlanProposalViewModel? PlanProposal { get; private init; }

    public bool IsPlanRow => PlanProposal is not null;

    public ProposalViewModel? Proposal { get; private init; }
    public AssistantRequestViewModel? Request { get; private init; }

    public bool IsProposalRow => Proposal is not null;
    public bool IsRequestRow => Request is not null;
    public bool IsWaitingRow => IsProposalRow || IsRequestRow || IsPlanRow;

    /// <summary>A request or a plan: both come from the Assistant and share the pill's colour.</summary>
    public bool IsAskRow => IsRequestRow || IsPlanRow;

    public string Key { get; }
    public string? Header { get; private set; }
    public PlanItem? Item { get; private set; }
    public string ProjectName { get; }

    public bool IsHeader => Header is not null;

    /// <summary>The "Needs me" group header is red, as in the prototype.</summary>
    public bool IsNeedsGroup => Header?.StartsWith("NEEDS", StringComparison.Ordinal) == true;
    public bool IsTicket => Item is not null;

    public string TicketId => Item?.TicketId ?? Proposal?.Id ?? Request?.State.Request.TicketId
        ?? (Request?.State.Request.Action == Galley.Core.Events.AssistantAction.DraftTicket ? "new" : IsPlanRow ? "plan" : "");
    public string Title => Item?.Title
        ?? (Proposal is { } p ? "Retro proposes: " + p.Title : Request?.Summary ?? PlanProposal?.Summary ?? "");

    /// <summary>Who waits: the retro (and its model) or the Assistant.</summary>
    public string WaitingWho => IsProposalRow ? "retro" : IsAskRow ? "assistant" : "";
    public string WaitingModel => Proposal?.Retro.Finished?.Model ?? Proposal?.LayerText
        ?? (PlanProposal is { } plan ? $"{plan.State.Proposed.Tickets.Count} tickets" : "");

    /// <summary>A run or a round of this ticket waits for the day's budget (it starts when the owner resumes it).</summary>
    public bool IsHeld { get; private set; }

    public void SetHeld(bool held)
    {
        if (held != IsHeld)
        {
            IsHeld = held;
            OnPropertyChanged(nameof(IsHeld));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(CanStartHere));
        }
    }

    public string StateText => IsHeld ? "waits · budget" : Item?.State switch
    {
        TicketState.NeedsYou => "needs you",
        TicketState.InReview => Item.PullRequestNumber is { } n ? $"PR #{n}" : "PR open",
        TicketState.Stopped when IsPaused => "paused",
        { } state => state.ToString().ToLowerInvariant(),
        null => IsProposalRow ? "proposal" : IsRequestRow ? "asks you" : IsPlanRow ? "plan to approve" : "",
    };

    public bool IsNeedsYou => Item?.State == TicketState.NeedsYou;
    public bool IsInReview => Item?.State == TicketState.InReview;
    public bool IsDone => Item?.State == TicketState.Done;
    public bool IsDropped => Item?.State == TicketState.Dropped;
    public bool IsRunning => Item?.State == TicketState.Running;

    /// <summary>A running row whose run was not asked to stop yet: the row offers Stop without being opened.</summary>
    public bool CanStopHere => IsRunning && Item?.LatestRun is { StopRequested: false };

    /// <summary>
    /// The row offers a start without being opened: a ticket whose last run failed or was stopped, unless the day's
    /// budget holds it. (A planned row has its own Start… button, which opens it: a first run is given its settings.)
    /// </summary>
    public bool CanStartHere => Item is { SourcePath: not null, State: TicketState.Failed or TicketState.Stopped or TicketState.Abandoned } && !IsHeld;

    /// <summary>Its last run was stopped and its worktree is known: the row's button goes on where it stopped, it does not start over.</summary>
    public bool GoesOnHere => Item is { State: TicketState.Stopped, LatestRun.WorktreePath: not null };

    public string StartHereText => GoesOnHere ? "▶" : "↻";

    public string StartHereTip => GoesOnHere ? "Go on where it stopped: the same worktree and the agent's same session, the same round"
        : "Start again: a new run from the base, with the last run's agent, model and budget";

    /// <summary>The header of the RUNNING group: it offers Stop all.</summary>
    public bool IsRunningGroup => Header?.StartsWith("RUNNING", StringComparison.Ordinal) == true;
    public bool IsPlanned => Item?.State == TicketState.Planned;
    public bool IsFailed => Item?.State is TicketState.Failed;
    public bool IsStopped => Item?.State is TicketState.Stopped;

    /// <summary>Stopped by a limit of the owner's, not by him or by a failure: it can be resumed where it stopped.</summary>
    public bool IsPaused => Item is { State: TicketState.Stopped, LatestRun.PausedBy: not null };
    public bool IsAbandoned => Item?.State is TicketState.Abandoned;

    public string Cost => Item is { RunCount: > 0 } i ? "$" + i.TotalCostUsd.ToString("0.000", CultureInfo.InvariantCulture) : "";
    public string Runs => Item is { RunCount: > 0 } i ? $"{i.RunCount} run{(i.RunCount == 1 ? "" : "s")}" : "";
    public string Branch => Item?.LatestRun?.Branch ?? "";
    public string Round => Item?.LatestRun is { Round: > 1 } run ? $"round {run.Round}" : "";

    /// <summary>When the latest run started, or "not run yet".</summary>
    public string When => Item?.LatestRun is { } run
        ? run.StartedAt.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.InvariantCulture)
        : IsTicket ? "not run yet" : "";

    // ── The row in the Runs table (prototype: Line) ───────────────────────────

    public bool IsPlannedRow => IsTicket && IsPlanned;
    public bool IsTableRow => IsTicket && !IsPlanned;

    /// <summary>The expanded row: its review, live output or result opens right under it.</summary>
    public bool IsExpanded { get; private set; }

    /// <summary>A ticket's expansion is the selected ticket's review; waiting rows have their own panels.</summary>
    public bool IsExpandedTicket => IsExpanded && IsTicket;

    /// <summary>False for the rows of a group the owner collapsed: only the group's header stays on screen.</summary>
    public bool IsShown { get; private set; } = true;

    /// <summary>A header whose group is collapsed.</summary>
    public bool IsCollapsed { get; private set; }

    public string Chevron => IsCollapsed ? "▸" : "▾";

    public void SetGroup(bool collapsed)
    {
        var shown = IsHeader || !collapsed;
        collapsed = IsHeader && collapsed;
        if (shown != IsShown || collapsed != IsCollapsed)
        {
            IsShown = shown;
            IsCollapsed = collapsed;
            OnPropertyChanged(nameof(IsShown));
            OnPropertyChanged(nameof(IsCollapsed));
            OnPropertyChanged(nameof(Chevron));
        }
    }

    public void SetExpanded(bool expanded)
    {
        if (expanded != IsExpanded)
        {
            IsExpanded = expanded;
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(IsExpandedTicket));
        }
    }

    public string AgentText => Item?.LatestRun?.Agent ?? "";
    public string ModelText => Item?.LatestRun is { } run ? run.RequestedModel ?? run.Model ?? "" : "";

    public bool IsWaiting => Item?.State is TicketState.Failed or TicketState.Stopped or TicketState.Abandoned;
    public bool IsMerged => IsDone;

    /// <summary>Elapsed while running, otherwise how long the latest run took.</summary>
    public string TimeText => Item?.LatestRun is not { } run ? ""
        : run.Status == RunStatus.Running ? CardLineViewModel.Clock(DateTimeOffset.Now - run.StartedAt)
        : run.FinishedAt is { } end ? CardLineViewModel.Clock(end - run.StartedAt) : "";

    /// <summary>Cost of all runs, or tokens for agents that report no cost.</summary>
    public string CostShort => Item switch
    {
        { RunCount: 0 } or null => "",
        { TotalCostUsd: > 0 } i => i.TotalCostUsd.ToString("0.00", CultureInfo.InvariantCulture),
        { LatestRun.Tokens: > 0 } i => (i.LatestRun!.Tokens / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => "",
    };

    public string TestsText => Item?.LatestRun?.Check is { } c ? c.Passed ? "pass" : "fail" : "–";
    public bool TestsFailed => Item?.LatestRun?.Check is { Passed: false };

    public string IntentScore => Item?.LatestRun?.Review is { Error: null, Intent.Count: > 0 } r
        ? $"{r.Intent.Count(v => v.Status == Galley.Core.Events.IntentStatus.Met)}/{r.Intent.Count}"
        : "–";

    /// <summary>A short note after the title: the round, or what waits.</summary>
    public string Hint => Item switch
    {
        { LatestRun.Round: > 1 } i => $"round {i.LatestRun!.Round}",
        { State: TicketState.InReview, PullRequestNumber: { } n } => $"PR #{n}",
        _ => "",
    };

    // The branch graph: where the run forked off (0..1 of the shown time) and where its head is.
    public double LaneStart { get; private set; }
    public double LaneEnd { get; private set; }
    public bool HasLane => IsTableRow && Item?.LatestRun is not null;
    public bool LaneLive => IsRunning;

    public void SetLanePosition(double fork, double head)
    {
        (LaneStart, LaneEnd) = (fork, head);
        OnPropertyChanged(nameof(LaneStart));
        OnPropertyChanged(nameof(LaneEnd));
    }

    public void SetLane(DateTimeOffset from, DateTimeOffset to)
    {
        if (Item?.LatestRun is not { } run || to <= from)
        {
            return;
        }

        double At(DateTimeOffset t) => Math.Clamp((t - from) / (to - from), 0, 1);
        LaneStart = At(run.StartedAt);
        LaneEnd = Math.Max(LaneStart + 0.04, At(run.Status == RunStatus.Running ? to : run.FinishedAt ?? to));
        OnPropertyChanged(nameof(LaneStart));
        OnPropertyChanged(nameof(LaneEnd));
    }

    /// <summary>Planned rows: what the project would start it on.</summary>
    public string Suggestion { get; set; } = "";

    /// <summary>What the ticket has to do with a plan in progress: "plan · waits for T-003", "plan · starts next"…</summary>
    public string PlanNote { get; private set; } = "";

    public bool HasPlanNote => PlanNote.Length > 0;

    /// <summary>For a planned row: the plan's word when it is part of one, otherwise what it would start on.</summary>
    public string PlannedNote => HasPlanNote ? PlanNote : "Starts on: " + Suggestion;

    /// <summary>
    /// Why starting this ticket by hand now is a mistake (it waits in a plan for work it builds on), or "".
    /// Such a row offers no Start… of its own; the start panel says this above the button.
    /// </summary>
    public string PlanWarning { get; private set; } = "";

    public bool HasPlanWarning => PlanWarning.Length > 0;

    public void SetPlanWarning(string warning)
    {
        if (warning != PlanWarning)
        {
            PlanWarning = warning;
            OnPropertyChanged(nameof(PlanWarning));
            OnPropertyChanged(nameof(HasPlanWarning));
        }
    }

    public void SetPlanNote(string note)
    {
        if (note != PlanNote)
        {
            PlanNote = note;
            OnPropertyChanged(nameof(PlanNote));
            OnPropertyChanged(nameof(HasPlanNote));
            OnPropertyChanged(nameof(PlannedNote));
        }
    }

    /// <summary>"⚠ T-004" when merging both would conflict, "≈ T-004" when they only change the same files.</summary>
    public string OverlapText { get; private set; } = "";

    public bool HasOverlap => OverlapText.Length > 0;
    public bool OverlapConflicts { get; private set; }

    public void SetOverlap(string text, bool conflicts)
    {
        if (text == OverlapText && conflicts == OverlapConflicts)
        {
            return;
        }

        (OverlapText, OverlapConflicts) = (text, conflicts);
        OnPropertyChanged(nameof(OverlapText));
        OnPropertyChanged(nameof(HasOverlap));
        OnPropertyChanged(nameof(OverlapConflicts));
    }

    public void Update(string? header, PlanItem? item)
    {
        Header = header;
        Item = item;
        OnPropertyChanged(string.Empty);
    }
}
