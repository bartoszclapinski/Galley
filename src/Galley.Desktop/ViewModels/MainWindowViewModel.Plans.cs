using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Planning;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>One ticket of a proposed plan, as the owner reads it before approving.</summary>
public sealed record PlanTicketLineViewModel(string Key, string Title, string Who, string Review, string Budget, string After, string Intent, string Description)
{
    public bool HasDescription => Description.Length > 0;
}

/// <summary>A plan the Assistant proposed, waiting for the owner: everything he approves with one click.</summary>
public sealed record PlanProposalViewModel(WorkPlanState State, string ProjectName, ProjectViewModel? Project)
{
    public string PlanId => State.Id;
    public string Goal => State.Proposed.Goal;
    public string Rationale => State.Proposed.Rationale ?? "";
    public bool HasRationale => Rationale.Length > 0;
    public string Summary => $"Plan: {Goal}";

    public string Totals => string.Create(CultureInfo.InvariantCulture,
        $"{State.Proposed.Tickets.Count} ticket{(State.Proposed.Tickets.Count == 1 ? "" : "s")} · budget ${State.Proposed.BudgetUsd:0.00} for the whole plan · up to {State.Proposed.MaxParallel} runs at once");

    public string Approving => "Approving creates these tickets and lets Galley start their runs by itself, within the plan's budget and today's budget. "
        + "A ticket that depends on others starts when you have merged them. Merging stays your click.";

    public IReadOnlyList<PlanTicketLineViewModel> Tickets => State.Proposed.Tickets.Select(t =>
    {
        var agent = t.Agent ?? Project?.Config?.Agent ?? AgentNames.ClaudeCode;
        var model = t.Model ?? Project?.Config?.Model;
        var reviewAgent = Project?.Config?.ReviewAgent ?? AgentNames.ClaudeCode;
        var review = t.Review ?? IntentReview.ReviewerModel(model, Project?.Config?.ReviewModel, reviewAgent) ?? IntentReview.Off;
        var budget = t.BudgetUsd ?? Project?.Config?.BudgetUsd ?? 1.00m;
        return new PlanTicketLineViewModel(
            t.Key,
            t.Title,
            agent + (model is null ? "" : " · " + model),
            review == IntentReview.Off ? "no review" : "review: " + review,
            "$" + budget.ToString("0.00", CultureInfo.InvariantCulture),
            t.DependsOn.Count == 0 ? "starts at once" : "after " + string.Join(", ", t.DependsOn),
            string.Join("\n", t.Intent.Select(l => "• " + l)),
            t.Description ?? "");
    }).ToList();
}

/// <summary>
/// Plans: the Assistant proposes how to do a piece of work, the owner approves it once, and Galley then creates
/// the tickets and starts their runs by itself — ready ones first, dependent ones when what they wait for is
/// merged — within the plan's budget. Nothing is repaired here: a plan that cannot go on stops and says why.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(2);

    private readonly WorkPlanProjection _plans = new();

    /// <summary>Tickets a run was just launched for, until the run shows up in the log (so nothing starts twice).</summary>
    private readonly Dictionary<string, (DateTimeOffset At, decimal BudgetUsd)> _planStarting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Why a plan's ticket could not be started (shown in the plan's strip).</summary>
    private readonly Dictionary<string, string> _planProblems = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Proposals that wait for the owner, for the Assistant panel.</summary>
    public ObservableCollection<PlanProposalViewModel> PendingPlans { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan))]
    public partial string PlanTitle { get; set; } = "";

    [ObservableProperty] public partial string PlanProgressText { get; set; } = "";
    [ObservableProperty] public partial string PlanNextText { get; set; } = "";

    /// <summary>The selected project has a plan in progress.</summary>
    public bool HasPlan => PlanTitle.Length > 0;

    private static string PlanKey(string projectPath, string ticketId) => Galley.Core.Projects.ProjectPaths.Normalize(projectPath) + "|" + ticketId;

    private decimal DefaultTicketBudget(ProjectViewModel project) => project.Config?.BudgetUsd ?? 1.00m;

    private WorkPlanProgress? ProgressOf(ProjectViewModel project) =>
        _plans.Approved(project.Path) is { } plan
            ? WorkPlanProgress.Of(plan, project.Items, _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)), _isHostAlive, DefaultTicketBudget(project))
            : null;

    /// <summary>The proposal that waits in a project, as a NEEDS ME row.</summary>
    private PlanRowViewModel? PlanRow(ProjectViewModel project) =>
        _plans.Pending(project.Path) is { } plan ? PlanRowViewModel.ForPlan(new PlanProposalViewModel(plan, project.Name, project), project.Name) : null;

    /// <summary>Approving a plan is the one confirmation for all of it: its tickets are created now, its runs start as they become possible.</summary>
    [RelayCommand]
    private Task ApprovePlan(PlanProposalViewModel? proposal) =>
        proposal is null || IsBusy || _plans.Find(proposal.PlanId) is not { IsPending: true } plan // decided or replaced meanwhile, or a second click
            ? Task.CompletedTask
            : RunActionAsync(async () =>
    {
        var project = Projects.FirstOrDefault(p => p.IsRegistered && Galley.Core.Projects.ProjectPaths.Same(p.Path, plan.Proposed.ProjectPath))
            ?? throw new InvalidOperationException("The plan's project is not among the projects any more.");
        if (ProgressOf(project) is { IsActive: true } active)
        {
            throw new InvalidOperationException($"{project.Name} already has a plan in progress (\"{active.Plan.Proposed.Goal}\"). Cancel it or let it finish first.");
        }

        if (WorkPlanRules.Problems(plan.Proposed) is { Count: > 0 } problems)
        {
            throw new InvalidOperationException("This plan cannot be carried out: " + string.Join("; ", problems));
        }

        var ids = new Dictionary<string, string>();
        foreach (var ticket in plan.Proposed.Tickets)
        {
            ids[ticket.Key] = await TicketWriter.WriteAsync(project.Path, ticket.Title, ticket.Intent, ticket.Description);
        }

        await _eventLog.AppendAsync(new WorkPlanDecided { RunId = plan.Id, Approved = true, DecidedBy = "desktop", TicketIds = ids });
        _lastBacklogLoad = DateTimeOffset.MinValue; // the new tickets
        StatusText = $"Plan approved: {ids.Count} ticket{(ids.Count == 1 ? "" : "s")} created ({string.Join(", ", ids.Values)}).";
    });

    [RelayCommand]
    private Task RejectPlan(PlanProposalViewModel? proposal) =>
        proposal is null || IsBusy || _plans.Find(proposal.PlanId) is not { IsPending: true }
            ? Task.CompletedTask
            : RunActionAsync(async () =>
            {
                await _eventLog.AppendAsync(new WorkPlanDecided { RunId = proposal.PlanId, Approved = false, DecidedBy = "desktop" });
                StatusText = "Plan rejected.";
            });

    /// <summary>Calling a plan off stops new runs from starting; running ones finish and its tickets stay in the backlog.</summary>
    [RelayCommand]
    private Task CancelPlan() => SelectedProject is { } project && ProgressOf(project) is { IsActive: true } progress
        ? RequestAsync(true,
            () => $"Cancel the plan \"{progress.Plan.Proposed.Goal}\"? No more of its runs will start. Running ones finish, and its tickets stay in the backlog.",
            async () =>
            {
                await _eventLog.AppendAsync(new WorkPlanCancelled { RunId = progress.Plan.Id, CancelledBy = "desktop" });
                StatusText = "Plan cancelled.";
            },
            needsTicket: false)
        : Task.CompletedTask;

    /// <summary>
    /// Starts what the approved plans allow now, and refreshes what the app shows about plans. Called on every
    /// refresh; it only ever starts a ticket that has no run yet.
    /// </summary>
    private void AdvancePlans()
    {
        var now = _now();
        foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
        {
            if (ProgressOf(project) is not { IsActive: true } progress)
            {
                continue;
            }

            // A launched run is in the log within seconds; one that never arrives did not start.
            foreach (var ticket in progress.Tickets)
            {
                var key = PlanKey(project.Path, ticket.TicketId);
                if (_planStarting.TryGetValue(key, out var launched)
                    && (ticket.Status != PlanTicketStatus.Ready || now - launched.At > StartGrace))
                {
                    _planStarting.Remove(key);
                    if (ticket.Status == PlanTicketStatus.Ready)
                    {
                        _planProblems.TryAdd(key, "its run did not start");
                    }
                }
            }

            var starting = progress.Tickets.Where(t => _planStarting.ContainsKey(PlanKey(project.Path, t.TicketId))).Select(t => t.TicketId).ToList();
            var held = progress.Tickets.Where(t => _planProblems.ContainsKey(PlanKey(project.Path, t.TicketId))).Select(t => t.TicketId).ToList();
            foreach (var ticket in progress.Startable(DefaultTicketBudget(project), [.. starting, .. held]))
            {
                if (!TryStart(project, ticket, now))
                {
                    break; // today's budget: later tickets wait too
                }
            }
        }

        RefreshPlanViews();
    }

    /// <returns>False when today's budget does not cover it (nothing was started).</returns>
    private bool TryStart(ProjectViewModel project, PlanTicketProgress ticket, DateTimeOffset now)
    {
        var key = PlanKey(project.Path, ticket.TicketId);
        if (project.Items.FirstOrDefault(i => string.Equals(i.TicketId, ticket.TicketId, StringComparison.OrdinalIgnoreCase)) is not { SourcePath: { } path })
        {
            return true; // its file is not loaded yet: the next refresh
        }

        var config = project.Config!;
        var agent = ticket.Ticket.Agent ?? config.Agent ?? AgentNames.ClaudeCode;
        var model = ticket.Ticket.Model ?? config.Model;
        var reviewAgent = config.ReviewAgent ?? AgentNames.ClaudeCode;
        var review = ticket.Ticket.Review ?? IntentReview.ReviewerModel(model, config.ReviewModel, reviewAgent) ?? IntentReview.Off;
        var budget = ticket.Ticket.BudgetUsd ?? DefaultTicketBudget(project);

        // Today's budget, counting what the runs launched a moment ago may spend (they are not in the log yet).
        var planned = DailyBudget.Planned(budget, agent, review == IntentReview.Off ? null : reviewAgent);
        var (spent, reserved) = DailyBudget.Today(_projection.Runs, CostSummary.Other(_retros, _assistant), now, TimeZoneInfo.Local, _isHostAlive);
        if (DailyBudget.Refusal(_config.DailyBudgetUsd, spent, reserved + _planStarting.Values.Sum(s => s.BudgetUsd), planned) is { } refusal)
        {
            _planHeldByDay = refusal;
            return false;
        }

        try
        {
            Launch(() => _launcher.Start(
                new LaunchRequest
                {
                    TicketPath = path, ProjectPath = project.Path, Agent = agent, Model = model, ReviewAgent = reviewAgent, ReviewModel = review,
                    BudgetUsd = budget, Allow = config.Allow,
                },
                reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => _planProblems[key] = reason)));
            _planStarting[key] = (now, planned);
        }
        catch (InvalidOperationException e)
        {
            _planProblems[key] = e.Message;
        }

        return true;
    }

    private string? _planHeldByDay;

    private void RefreshPlanViews()
    {
        var pending = Projects.Where(p => p.IsRegistered)
            .Select(p => _plans.Pending(p.Path) is { } plan ? new PlanProposalViewModel(plan, p.Name, p) : null)
            .Where(p => p is not null).Select(p => p!).ToList();
        if (!pending.SequenceEqual(PendingPlans))
        {
            PendingPlans.Clear();
            foreach (var plan in pending)
            {
                PendingPlans.Add(plan);
            }

            OnPropertyChanged(nameof(AssistantButtonText));
            OnPropertyChanged(nameof(PendingAssistantRequests));
        }

        // Every ticket row says what it has to do with a plan.
        foreach (var project in Projects)
        {
            var progress = project.IsRegistered ? ProgressOf(project) : null;
            foreach (var row in project.Rows.Where(r => r.IsTicket))
            {
                var ticket = progress is { IsActive: true } ? progress.Tickets.FirstOrDefault(t => string.Equals(t.TicketId, row.TicketId, StringComparison.OrdinalIgnoreCase)) : null;
                row.SetPlanNote(ticket is null ? "" : _planProblems.TryGetValue(PlanKey(project.Path, ticket.TicketId), out var problem) ? "plan · could not start: " + problem : ticket.Status switch
                {
                    PlanTicketStatus.Waiting => "plan · waits for " + string.Join(", ", ticket.WaitsFor),
                    PlanTicketStatus.Blocked => "plan · blocked: " + string.Join(", ", ticket.WaitsFor) + " will not be merged",
                    PlanTicketStatus.Ready => "plan · starts next",
                    _ => "plan",
                });
            }
        }

        if (SelectedProject is not { IsRegistered: true } selected || ProgressOf(selected) is not { IsActive: true } current)
        {
            (PlanTitle, PlanProgressText, PlanNextText) = ("", "", "");
            _planHeldByDay = null;
            return;
        }

        PlanTitle = current.Plan.Proposed.Goal;
        PlanProgressText = string.Create(CultureInfo.InvariantCulture,
            $"{current.Merged} of {current.Tickets.Count} merged · ${current.SpentUsd:0.00} of ${current.Plan.Proposed.BudgetUsd:0.00} spent");

        string Ids(PlanTicketStatus status) => string.Join(", ", current.Tickets.Where(t => t.Status == status).Select(t => t.TicketId));
        var problems = current.Tickets.Where(t => _planProblems.ContainsKey(PlanKey(selected.Path, t.TicketId)))
            .Select(t => $"{t.TicketId} could not start: {_planProblems[PlanKey(selected.Path, t.TicketId)]}").ToList();
        PlanNextText = string.Join(" · ", new[]
        {
            problems.Count > 0 ? string.Join("; ", problems) : null,
            current.Held(DefaultTicketBudget(selected)) is { } held ? "stopped: " + held : null,
            Ids(PlanTicketStatus.Ready).Length > 0 && _planHeldByDay is { } day ? "stopped: " + day : null,
            Ids(PlanTicketStatus.Running) is { Length: > 0 } running ? "running: " + running : null,
            Ids(PlanTicketStatus.NeedsYou) is { Length: > 0 } needs ? "waits for you: " + needs : null,
            Ids(PlanTicketStatus.Stuck) is { Length: > 0 } stuck ? "failed or stopped, yours to decide: " + stuck : null,
            Ids(PlanTicketStatus.Ready) is { Length: > 0 } ready ? "starts next: " + ready : null,
            Ids(PlanTicketStatus.Waiting) is { Length: > 0 } waiting ? "waits for a merge: " + waiting : null,
            Ids(PlanTicketStatus.Blocked) is { Length: > 0 } blocked ? "blocked by a dropped ticket: " + blocked : null,
        }.Where(part => part is not null));
        if (Ids(PlanTicketStatus.Ready).Length == 0)
        {
            _planHeldByDay = null;
        }
    }
}
