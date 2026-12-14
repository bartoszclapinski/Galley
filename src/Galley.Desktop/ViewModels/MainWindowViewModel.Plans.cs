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

/// <summary>
/// One ticket of a proposed plan, as the owner reads it before approving. What it is about is the Assistant's;
/// the agent, the model with its effort, the review and the budget are the owner's to change here.
/// </summary>
public sealed partial class PlanTicketLineViewModel : ObservableObject
{
    private readonly Action _changed;
    private readonly bool _ready;
    private string _agent;
    private string _model;
    private string _review;

    public PlanTicketLineViewModel(PlanTicket ticket, string agent, string model, string reviewAgent, string review, decimal? budget,
        Func<string, IReadOnlyList<ModelChoice>> catalog, Action changed)
    {
        (Ticket, _agent, _model, _review, _changed) = (ticket, agent, model, review, changed);
        BudgetText = budget?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";
        Model = new ModelPickViewModel(() => _agent, () => _model, v => { _model = v; Changed(); }, catalog) { SetAgent = a => { _agent = a; Changed(); } };
        Review = new ModelPickViewModel(() => reviewAgent, () => _review, v => { _review = v; Changed(); }, catalog, IntentReview.Off) { DefaultName = "automatic" };
        _ready = true;
    }

    public PlanTicket Ticket { get; }
    public string Key => Ticket.Key;
    public string Title => Ticket.Title;
    public string Agent => _agent;
    public string After => (Ticket.DependsOn.Count == 0 ? "starts at once" : "after " + string.Join(", ", Ticket.DependsOn)) + (Ticket.Security ? " · security review" : "");
    public string Intent => string.Join("\n", Ticket.Intent.Select(l => "• " + l));
    public string Description => Ticket.Description ?? "";
    public bool HasDescription => Description.Length > 0;

    /// <summary>The author: the agent, its model and effort.</summary>
    public ModelPickViewModel Model { get; }

    /// <summary>The reviewer's model and effort, or "off".</summary>
    public ModelPickViewModel Review { get; }

    /// <summary>What the run may spend, in USD; empty (or 0) = no amount of its own.</summary>
    [ObservableProperty] public partial string BudgetText { get; set; } = "";

    /// <summary>The name for the ticket's branch; empty = named by the project's pattern when the plan is approved.</summary>
    [ObservableProperty] public partial string BranchText { get; set; } = "";

    partial void OnBudgetTextChanged(string value) => Changed();

    public decimal? Budget => Amount(BudgetText);

    private bool HasNoBudget => BudgetText.Trim().TrimStart('$').Replace(',', '.').Trim('0', '.').Length == 0;

    public string ProfileText => Ticket.Profile is { } profile ? "profile " + profile : "";
    public bool HasProfile => Ticket.Profile is not null;

    /// <summary>The settings in one line, for the short card in the Assistant panel.</summary>
    public string Settings => string.Join(" · ",
        (Ticket.Profile is { } profile ? profile + ": " : "") + Agent + (_model.Length == 0 ? "" : " · " + _model),
        _review == IntentReview.Off ? "no review" : "review: " + (_review.Length == 0 ? "automatic" : _review),
        HasNoBudget ? "no limit" : "$" + (Budget?.ToString("0.00", CultureInfo.InvariantCulture) ?? "?"));

    /// <summary>The ticket with the settings as they stand now.</summary>
    public PlanTicket Edited() => Ticket with
    {
        Agent = _agent,
        Branch = Galley.Core.Git.BranchNames.Clean(BranchText) is { Length: > 0 } branch ? branch : null,
        Model = _model.Length == 0 ? null : _model,
        Review = _review.Length == 0 ? null : _review,
        BudgetUsd = HasNoBudget ? null : Budget ?? throw new InvalidOperationException($"The budget of \"{Title}\" is not an amount in USD (empty = no limit)."),
    };

    /// <summary>A positive amount typed by the owner ("3", "3.50", "3,50", "$3"), or null.</summary>
    public static decimal? Amount(string? text) =>
        decimal.TryParse((text ?? "").Trim().TrimStart('$').Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0 ? amount : null;

    private void Changed()
    {
        if (_ready)
        {
            OnPropertyChanged(nameof(Settings));
            _changed();
        }
    }
}

/// <summary>
/// A plan the Assistant proposed, waiting for the owner: everything he approves with one click, after changing
/// the models, the review and the budgets if he wants to.
/// </summary>
public sealed partial class PlanProposalViewModel : ObservableObject
{
    public PlanProposalViewModel(WorkPlanState state, string projectName, ProjectViewModel? project, Func<string, IReadOnlyList<ModelChoice>> catalog)
    {
        (State, ProjectName, Project) = (state, projectName, project);
        BudgetText = state.Proposed.BudgetUsd.ToString("0.00", CultureInfo.InvariantCulture);
        Tickets = state.Proposed.Tickets.Select(t =>
        {
            var agent = t.Agent ?? project?.Config?.Agent ?? AgentNames.ClaudeCode;
            var model = t.Model ?? (t.Profile is null ? project?.Config?.Model : null); // a profile without a model means the agent's default
            var reviewAgent = project?.Config?.ReviewAgent ?? AgentNames.ClaudeCode;
            var review = t.Review ?? IntentReview.ReviewerModel(model, project?.Config?.ReviewModel, reviewAgent) ?? IntentReview.Off;
            return new PlanTicketLineViewModel(t, agent, model ?? "", reviewAgent, review, t.BudgetUsd ?? project?.Config?.BudgetUsd, catalog, TotalsChanged);
        }).ToList();
    }

    public WorkPlanState State { get; }
    public string ProjectName { get; }
    public ProjectViewModel? Project { get; }
    public IReadOnlyList<PlanTicketLineViewModel> Tickets { get; } = [];

    public string PlanId => State.Id;
    public string Goal => State.Proposed.Goal;
    public string Rationale => State.Proposed.Rationale ?? "";
    public bool HasRationale => Rationale.Length > 0;
    public string Summary => $"Plan: {Goal}";

    /// <summary>What all the plan's runs together may spend, in USD.</summary>
    [ObservableProperty] public partial string BudgetText { get; set; } = "";

    partial void OnBudgetTextChanged(string value) => TotalsChanged();

    private string Count => $"{Tickets.Count} ticket{(Tickets.Count == 1 ? "" : "s")}";

    /// <summary>For the opened plan, where the plan's budget is a field of its own.</summary>
    public string TicketTotals => string.Create(CultureInfo.InvariantCulture,
        $"{Count} · their budgets add up to ${Tickets.Sum(t => t.Budget ?? 0):0.00} · up to {State.Proposed.MaxParallel} runs at once");

    public string Totals => string.Create(CultureInfo.InvariantCulture,
        $"{Count} · {PlanBudget(BudgetText) switch { 0 => "no limit", { } amount => $"budget ${amount:0.00}", null => "budget ?" }} for the whole plan · up to {State.Proposed.MaxParallel} runs at once");

    /// <summary>The plan's budget as typed: a positive amount, 0 or nothing for no limit, null when it is not an amount.</summary>
    public static decimal? PlanBudget(string? text) =>
        string.IsNullOrWhiteSpace(text) ? 0
        : decimal.TryParse(text.Trim().TrimStart('$').Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount >= 0 ? amount
        : null;

    public string Approving => "Approving creates these tickets and starts the plan: Galley starts the runs by itself, in the plan's order, "
        + "within the plan's budget and today's budget. A ticket that depends on others starts when those are merged.";

    /// <summary>The plan with the settings as they stand now.</summary>
    /// <summary>What approving the plan changes in the project besides its tickets: commands agents may run, setup and check. "" when nothing.</summary>
    public string CommandsText
    {
        get
        {
            var plan = State.Proposed;
            var when = plan.CommandsFrom is { } key ? $"once \"{plan.Tickets.FirstOrDefault(t => t.Key == key)?.Title ?? key}\" is merged" : "from now on";
            return string.Join("\n", new[]
            {
                GoalNote.Length > 0 ? GoalNote : null,
                plan.Allow.Count > 0 ? "Approving also lets this project's agents run: " + string.Join(", ", plan.Allow) : null,
                plan.Setup is { } setup ? $"Setup in every new worktree, {when}: {setup}" : null,
                plan.Check is { } check ? $"Check after every run, {when}: {check}" : null,
            }.Where(line => line is not null));
        }
    }

    public bool HasCommandsText => CommandsText.Length > 0;

    /// <summary>Why the project's goal did not approve this plan by itself, so it waits for the owner; "" otherwise.</summary>
    public string GoalNote
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(CommandsText));
                OnPropertyChanged(nameof(HasCommandsText));
            }
        }
    } = "";

    public WorkPlanProposed Edited() => State.Proposed with
    {
        Tickets = Tickets.Select(t => t.Edited()).ToList(),
        BudgetUsd = PlanBudget(BudgetText) ?? throw new InvalidOperationException("The plan's budget is not an amount in USD (0 = no limit)."),
    };

    private void TotalsChanged()
    {
        OnPropertyChanged(nameof(Totals));
        OnPropertyChanged(nameof(TicketTotals));
    }
}

/// <summary>
/// Plans: the Assistant proposes how to do a piece of work and the owner approves it once, which creates the
/// tickets. When he starts the plan, Galley starts their runs by itself — ready ones first, dependent ones when
/// what they wait for is merged — within the plan's budget. Nothing is repaired here: a plan that cannot go on stops and says why.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(2);

    private readonly WorkPlanProjection _plans = new();

    /// <summary>Tickets a run was just launched for, until the run shows up in the log (so nothing starts twice).</summary>
    private readonly Dictionary<string, (DateTimeOffset At, decimal BudgetUsd)> _planStarting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why a plan's ticket could not be started (shown in the plan's strip). Such a ticket is passed over, without
    /// holding a slot or budget; the problem is forgotten when the ticket got going another way, and after
    /// <see cref="ProblemRetryAfter"/> the plan tries it again.
    /// </summary>
    private readonly Dictionary<string, (DateTimeOffset At, string Reason)> _planProblems = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ProblemRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>Proposals that wait for the owner, for the Assistant panel.</summary>
    public ObservableCollection<PlanProposalViewModel> PendingPlans { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan))]
    public partial string PlanTitle { get; set; } = "";

    [ObservableProperty] public partial string PlanProgressText { get; set; } = "";
    [ObservableProperty] public partial string PlanNextText { get; set; } = "";

    /// <summary>The selected project's plan is approved but not started: the strip offers Start plan.</summary>
    [ObservableProperty] public partial bool PlanWaitsForStart { get; set; }

    /// <summary>The selected project has a plan in progress.</summary>
    public bool HasPlan => PlanTitle.Length > 0;

    private static string PlanKey(string projectPath, string ticketId) => Galley.Core.Projects.ProjectPaths.Normalize(projectPath) + "|" + ticketId;

    /// <summary>
    /// What a ticket of a plan may spend when the plan gives it no amount: the project's budget, else the owner's
    /// budget per run, else 0 = no amount of its own. Such a ticket starts while anything is left of the plan's budget.
    /// </summary>
    private decimal DefaultTicketBudget(ProjectViewModel project) => RunBudgetOrOpen(project.Config);

    private WorkPlanProgress? ProgressOf(ProjectViewModel project) =>
        _plans.Approved(project.Path) is { } plan
            ? WorkPlanProgress.Of(plan, project.Items, _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)), _isHostAlive, DefaultTicketBudget(project))
            : null;

    /// <summary>The proposal that waits in a project, as a NEEDS ME row.</summary>
    private PlanRowViewModel? PlanRow(ProjectViewModel project) =>
        _plans.Pending(project.Path) is { } plan ? PlanRowViewModel.ForPlan(CardFor(plan, project), project.Name) : null;

    /// <summary>One card per waiting plan, kept while it waits: the owner's changes to it live there until he approves.</summary>
    private readonly Dictionary<string, PlanProposalViewModel> _planCards = [];

    private PlanProposalViewModel CardFor(WorkPlanState plan, ProjectViewModel project)
    {
        if (!_planCards.TryGetValue(plan.Id, out var card))
        {
            _planCards[plan.Id] = card = new PlanProposalViewModel(plan, project.Name, project, ModelsFor);
        }

        return card;
    }

    /// <summary>
    /// Approving a plan is the one confirmation of its content and the owner's go: its tickets are created and the
    /// plan is started, so Galley starts its runs as they become possible. (<see cref="StartPlan"/> is for a plan
    /// approved before this was one step.)
    /// </summary>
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

        var approved = proposal.Edited(); // with the owner's models, review and budgets
        if (WorkPlanRules.Problems(approved, byOwner: true) is { Count: > 0 } problems)
        {
            throw new InvalidOperationException("This plan cannot be carried out: " + string.Join("; ", problems));
        }

        var ids = await ApprovePlanAsync(project, plan, approved, decidedBy: "desktop");
        StatusText = $"Plan approved: {ids.Count} ticket{(ids.Count == 1 ? "" : "s")} created ({string.Join(", ", ids.Values)}). The plan is started: Galley starts its runs in order.";
    });

    /// <summary>
    /// Writes the plan's tickets, records the approval, allows the commands it names and starts it. The owner's
    /// click and a goal's approval (<see cref="AdvanceGoalsAsync"/>, decidedBy "goal") both end here.
    /// </summary>
    private async Task<Dictionary<string, string>> ApprovePlanAsync(ProjectViewModel project, WorkPlanState plan, WorkPlanProposed approved, string decidedBy)
    {
        var ids = new Dictionary<string, string>();
        foreach (var ticket in approved.Tickets)
        {
            ids[ticket.Key] = await TicketWriter.WriteAsync(project.Path, ticket.Title, ticket.Intent, ticket.Description, security: ticket.Security);
        }

        await _eventLog.AppendAsync(new WorkPlanDecided { RunId = plan.Id, Approved = true, DecidedBy = decidedBy, TicketIds = ids, Tickets = approved.Tickets, BudgetUsd = approved.BudgetUsd });
        if (approved.Allow.Count > 0)
        {
            await AllowCommandsAsync(project, approved.Allow); // before the first run: the first ticket may need them
        }

        await _eventLog.AppendAsync(new WorkPlanStarted { RunId = plan.Id, StartedBy = decidedBy });
        _planCards.Remove(plan.Id);
        _lastBacklogLoad = DateTimeOffset.MinValue; // the new tickets
        return ids;
    }

    /// <summary>The owner's go: from now on Galley starts the plan's runs as they become possible.</summary>
    [RelayCommand]
    private Task StartPlan() => !IsBusy && SelectedProject is { } project && ProgressOf(project) is { WaitsForStart: true } progress
        ? RunActionAsync(async () =>
        {
            await _eventLog.AppendAsync(new WorkPlanStarted { RunId = progress.Plan.Id, StartedBy = "desktop" });
            StatusText = "Plan started.";
        })
        : Task.CompletedTask;

    [RelayCommand]
    private Task RejectPlan(PlanProposalViewModel? proposal) =>
        proposal is null || IsBusy || _plans.Find(proposal.PlanId) is not { IsPending: true }
            ? Task.CompletedTask
            : RunActionAsync(async () =>
            {
                await _eventLog.AppendAsync(new WorkPlanDecided { RunId = proposal.PlanId, Approved = false, DecidedBy = "desktop" });
                StatusText = "Plan rejected.";
            });

    private async Task AskAboutPlanAsync(ProjectViewModel project, WorkPlanProgress progress)
    {
        await RequestAsync(
            () => SelectedProject == project && ProgressOf(project) is { IsActive: true } now && now.Plan.Id == progress.Plan.Id, // still this plan, still in progress
            true,
            () => $"Cancel the plan \"{progress.Plan.Proposed.Goal}\"? No more of its runs will start. Running ones finish, and its tickets stay in the backlog.",
            async () =>
            {
                await _eventLog.AppendAsync(new WorkPlanCancelled { RunId = progress.Plan.Id, CancelledBy = "desktop" });
                StatusText = "Plan cancelled.";
            },
            needsTicket: false);
        if (ConfirmText is not null)
        {
            _confirmingPlan = true;
            OnPropertyChanged(nameof(IsConfirming));
            OnPropertyChanged(nameof(IsConfirmingPlan));
        }
    }

    /// <summary>Calling a plan off stops new runs from starting; running ones finish and its tickets stay in the backlog.</summary>
    [RelayCommand]
    private Task CancelPlan() => !IsBusy && SelectedProject is { } project && ProgressOf(project) is { IsActive: true } progress
        ? AskAboutPlanAsync(project, progress)
        : Task.CompletedTask;

    /// <summary>The project's allow list gains the commands a plan's agents need; the owner approved them with the plan.</summary>
    private async Task AllowCommandsAsync(ProjectViewModel project, IReadOnlyList<string> rules)
    {
        var config = await Galley.Core.Projects.GalleyConfig.LoadAsync(_configPath);
        var own = config.Projects.FirstOrDefault(p => Galley.Core.Projects.ProjectPaths.Same(p.Path, project.Path))
            ?? throw new InvalidOperationException($"{project.Name} is not in projects.json any more.");
        var updated = own with { Allow = [.. own.Allow, .. rules.Where(r => !own.Allow.Contains(r))] };
        await (config with { Projects = config.Projects.Select(p => p == own ? updated : p).ToList() }).SaveAsync(_configPath);
        _lastBacklogLoad = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Writes the setup and check an approved plan named to its project once they are due: at the approval, or when
    /// the ticket they wait for (a new project's skeleton) is merged. Called on every refresh before the plans
    /// advance, so the next ticket already runs with them.
    /// </summary>
    /// <returns>True when a project's commands changed: its settings must be read again before anything starts.</returns>
    private async Task<bool> SetDuePlanCommandsAsync()
    {
        var changed = false;
        foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
        {
            if (ProgressOf(project) is not { CommandsDue: true } progress)
            {
                continue;
            }

            var plan = progress.Plan.Proposed;
            try
            {
                StatusText = await SetProjectCommandsAsync(project, plan.Setup, plan.Check);
                await _eventLog.AppendAsync(new WorkPlanCommandsSet { RunId = plan.RunId, Setup = plan.Setup, Check = plan.Check });
                changed = true;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                StatusText = $"The plan's setup and check could not be written for {project.Name}: {e.Message}";
            }
        }

        return changed;
    }

    /// <summary>
    /// Starts what the approved plans allow now, and refreshes what the app shows about plans. Called on every
    /// refresh; it only ever starts a ticket that has no run yet.
    /// </summary>
    private void AdvancePlans()
    {
        var now = _now();
        foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
        {
            var waiting = _held.Waiting(project.Path);
            var active = ProgressOf(project) is { IsActive: true } going ? going : null;

            // Waiting work whose ticket moved on (merged, dropped, started another way, another round) leaves the queue
            // by itself, so the table stops saying it waits and Resume paused cannot start it.
            foreach (var hold in waiting.Where(h => h.HeldBy != HeldByPlan))
            {
                var item = hold.TicketId is { } id ? project.Items.FirstOrDefault(i => i.TicketId == id) : null;
                if (project.Items.Count > 0 && HeldWorkProjection.Overtaken(hold, item) is { } overtaken)
                {
                    _planQueue.Add(new WorkReleased { RunId = hold.RunId, Started = false, ReleasedBy = "desktop", Outcome = $"No longer possible: {overtaken}." });
                }
            }

            // A ticket the plan put in the queue and no longer starts (the plan was cancelled, the ticket ran) leaves the queue.
            foreach (var hold in waiting.Where(h => h.HeldBy == HeldByPlan))
            {
                if (active?.Tickets.FirstOrDefault(t => string.Equals(t.TicketId, hold.TicketId, StringComparison.OrdinalIgnoreCase)) is not { Status: PlanTicketStatus.Ready })
                {
                    _planQueue.Add(new WorkReleased { RunId = hold.RunId, Started = false, ReleasedBy = "desktop", Outcome = "The plan does not start it any more." });
                }
                else if (hold.OccurredAt.ToLocalTime().Date < now.ToLocalTime().Date)
                {
                    // Held by a day's budget that is over: out of the queue, and the plan starts it like any ready
                    // ticket on the next refresh, against the new day's budget (the owner's decision of 2026-12-14).
                    _planQueue.Add(new WorkReleased { RunId = hold.RunId, Started = false, ReleasedBy = "desktop", Outcome = "A new day: the plan starts it again." });
                }
            }

            if (active is not { } progress)
            {
                // No plan in progress here: nothing of an earlier one is remembered.
                foreach (var stale in _planProblems.Keys.Where(k => k.StartsWith(PlanKey(project.Path, ""), StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    _planProblems.Remove(stale);
                }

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
                        _planProblems.TryAdd(key, (now, "its run did not start"));
                    }
                }

                if (_planProblems.TryGetValue(key, out var problem) && (ticket.Status != PlanTicketStatus.Ready || now - problem.At > ProblemRetryAfter))
                {
                    _planProblems.Remove(key); // it runs (started by hand, resumed) or is done; or it is time for another try
                }
            }

            // A ticket of the plan waits for today's budget: the plan goes on when the owner resumes it, not by itself.
            if (waiting.FirstOrDefault(h => h.Kind == "run" && progress.Tickets.Any(t => t.Status == PlanTicketStatus.Ready && string.Equals(t.TicketId, h.TicketId, StringComparison.OrdinalIgnoreCase))) is { } queued)
            {
                _planHeldByDay = queued.Reason + " Resume paused goes on.";
                continue;
            }

            var starting = progress.Tickets.Where(t => _planStarting.ContainsKey(PlanKey(project.Path, t.TicketId))).Select(t => t.TicketId).ToList();
            var held = progress.Tickets.Where(t => _planProblems.ContainsKey(PlanKey(project.Path, t.TicketId))).Select(t => t.TicketId).ToList();
            var given = progress.Tickets.Where(t => _planStarting.ContainsKey(PlanKey(project.Path, t.TicketId)))
                .ToDictionary(t => t.TicketId, t => _planStarting[PlanKey(project.Path, t.TicketId)].BudgetUsd, StringComparer.OrdinalIgnoreCase);
            // Started by hand a moment ago (not in the log yet): on its way like the plan's own starts.
            var byHand = progress.Tickets.Where(t => t.Status == PlanTicketStatus.Ready && !starting.Contains(t.TicketId)
                    && project.Items.FirstOrDefault(i => string.Equals(i.TicketId, t.TicketId, StringComparison.OrdinalIgnoreCase)) is { } item && IsStarting(project.Path, item))
                .Select(t => t.TicketId).ToList();
            foreach (var ticket in progress.Startable(DefaultTicketBudget(project), [.. starting, .. byHand], given, skip: held))
            {
                if (!TryStart(project, ticket, now))
                {
                    break; // today's budget: this ticket is in the queue now, and later tickets wait too
                }
            }
        }

        RefreshPlanViews();
    }

    /// <summary>How a plan's ticket runs: what the plan says, and the project's settings where it says nothing.</summary>
    private static (string Agent, string? Model, string ReviewAgent, string Review) PlanSettings(Galley.Core.Projects.ProjectConfig config, PlanTicket ticket)
    {
        var agent = ticket.Agent ?? config.Agent ?? AgentNames.ClaudeCode;
        var model = ticket.Model ?? (ticket.Profile is null ? config.Model : null); // a profile without a model means the agent's default
        var reviewAgent = config.ReviewAgent ?? AgentNames.ClaudeCode;
        return (agent, model, reviewAgent, ticket.Review ?? IntentReview.ReviewerModel(model, config.ReviewModel, reviewAgent) ?? IntentReview.Off);
    }

    /// <summary>
    /// A ticket of the project's plan that has not run yet: the start fields show what the plan gave it, so a start
    /// by hand runs as the plan would, and the owner sees the plan's settings rather than the project's.
    /// </summary>
    private void PrefillFromPlan(PlanItem? item)
    {
        if (item is not { RunCount: 0 } || SelectedProject is not { Config: { } config } project
            || ProgressOf(project)?.Tickets.FirstOrDefault(t => string.Equals(t.TicketId, item.TicketId, StringComparison.OrdinalIgnoreCase)) is not { } planned)
        {
            return;
        }

        StartProfile = _config.FindProfile(planned.Ticket.Profile)?.Name ?? NoProfile;
        var (agent, model, reviewAgent, review) = PlanSettings(config, planned.Ticket);
        (StartAgent, StartModel, StartReviewAgent, StartReviewModel) = (KnownAgent(agent), model ?? "", KnownAgent(reviewAgent), review);
        if (planned.Ticket.BudgetUsd is { } budget)
        {
            StartBudget = budget.ToString("0.00", CultureInfo.InvariantCulture); // typing an amount ticks it
        }
    }

    /// <summary>
    /// A ticket that ran before: the next round (Send back, Update with base, Start again) goes on as the last run
    /// went, with its agent, model and reviewer, not the project's defaults. The owner can still change them.
    /// </summary>
    private void PrefillFromLatestRun(PlanItem? item)
    {
        // A run with a profile keeps it, and the profile fills the fields (see OnSelectedRowChanged).
        if (item?.LatestRun is not { } latest || _config.FindProfile(latest.Profile) is not null)
        {
            return;
        }

        if (latest.Model is { } model)
        {
            (StartAgent, StartModel) = (KnownAgent(latest.Agent), model);
        }
        else if (KnownAgent(latest.Agent) != StartAgent)
        {
            (StartAgent, StartModel) = (KnownAgent(latest.Agent), ""); // that agent's default model
        }

        if (latest.Review is { Error: null, Model: { } reviewModel } review)
        {
            (StartReviewAgent, StartReviewModel) = (KnownAgent(review.Agent), reviewModel);
        }
    }

    /// <summary>What <see cref="AdvancePlans"/> wants recorded about the queue; written right after it, in the same refresh.</summary>
    private readonly List<RunEvent> _planQueue = [];

    /// <returns>False when today's budget does not cover it: nothing was started, the ticket goes to the queue.</returns>
    private bool TryStart(ProjectViewModel project, PlanTicketProgress ticket, DateTimeOffset now)
    {
        var key = PlanKey(project.Path, ticket.TicketId);
        if (project.Items.FirstOrDefault(i => string.Equals(i.TicketId, ticket.TicketId, StringComparison.OrdinalIgnoreCase)) is not { SourcePath: { } path })
        {
            return true; // its file is not loaded yet: the next refresh
        }

        var config = project.Config!;
        var (agent, model, reviewAgent, review) = PlanSettings(config, ticket.Ticket);

        // The agent's own usage limit is used up: nothing is started into it. Nothing is queued either; the plan
        // looks again on every refresh and goes on by itself once the window renews.
        if (Galley.Core.Runs.UsageLimits.Now(_projection.Limits.GetValueOrDefault(agent), now) is { } usedUp)
        {
            _planHeldByDay = usedUp.Text(TimeZoneInfo.Local) + " The plan goes on by itself then.";
            return false;
        }

        var budget = ticket.Ticket.BudgetUsd ?? DefaultTicketBudget(project);
        var (spent, reserved) = DailyBudget.Today(_projection.Runs, CostSummary.Other(_retros, _assistant), now, TimeZoneInfo.Local, _isHostAlive);

        // A ticket without an amount of its own gets its share of what is left of the plan, and no more than is left
        // of the day: an amount like any other from here on, held for it and counted against both.
        var costs = DailyBudget.Planned(1m, agent, review == IntentReview.Off ? null : reviewAgent) > 0;
        if (budget == 0 && costs && ticket.GrantUsd is { } grant)
        {
            var dayLeft = DailyBudget.Left(_config.DailyBudgetUsd, spent, reserved + _planStarting.Values.Sum(s => s.BudgetUsd));
            budget = dayLeft is { } rest ? Math.Min(grant, Math.Max(0, rest)) : grant;
            if (budget < WorkPlanProgress.SmallestGrantUsd)
            {
                budget = 0; // nothing left of the day: it waits, below, like any run without an amount
            }
        }

        // Today's budget, counting what the runs launched a moment ago may spend (they are not in the log yet).
        var planned = DailyBudget.Planned(budget, agent, review == IntentReview.Off ? null : reviewAgent);
        var request = new LaunchRequest
        {
            // Deleted since: the agent and model written in the plan still hold. None in the plan: not the project's default either.
            Profile = _config.FindProfile(ticket.Ticket.Profile)?.Name ?? (config.Profile is null ? null : Galley.Core.Projects.AgentProfile.None),
            TicketPath = path, ProjectPath = project.Path, Agent = agent, Model = model, ReviewAgent = reviewAgent, ReviewModel = review,
            BudgetUsd = budget, Allow = config.Allow, BaseRef = MergedBase(project, ticket), Branch = ticket.Ticket.Branch,
        };
        var open = budget == 0 && costs;
        if ((DailyBudget.Refusal(_config.DailyBudgetUsd, spent, reserved + _planStarting.Values.Sum(s => s.BudgetUsd), planned) ?? (open ? NothingLeftToday() : null)) is { } refusal)
        {
            _planHeldByDay = refusal + " Resume paused goes on.";
            _planQueue.Add(new WorkHeld
            {
                RunId = HeldWorkProjection.NewId(), ProjectPath = project.Path, Kind = "run", TicketId = ticket.TicketId, Summary = $"{ticket.TicketId} (plan)",
                Arguments = ProcessRunLauncher.BuildArguments(request), PlannedUsd = planned, OpenBudget = open, Reason = refusal, HeldBy = HeldByPlan,
            });
            return false;
        }

        try
        {
            Launch(() => _launcher.Start(request, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _planProblems[key] = (_now(), reason);
                _planStarting.Remove(key); // it did not start: it holds no slot and no budget
            })));
            _planStarting[key] = (now, planned);
        }
        catch (InvalidOperationException e)
        {
            _planProblems[key] = (now, e.Message);
        }

        return true;
    }

    /// <summary>
    /// A ticket that waited for others starts from where they were merged (the branch on GitHub), not from what
    /// happens to be checked out in the project folder, which does not have their work yet.
    /// </summary>
    private string? MergedBase(ProjectViewModel project, PlanTicketProgress ticket)
    {
        if (ticket.Ticket.DependsOn.Count == 0 || ProgressOf(project) is not { } progress)
        {
            return null;
        }

        var before = ticket.Ticket.DependsOn.Select(key => progress.Plan.TicketIdOf(key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var branch = _projection.Runs
            .Where(r => before.Contains(r.TicketId) && r.Decision is { Decision: TicketDecision.Merged } && Plan.BelongsTo(r, project.Path))
            .OrderByDescending(r => r.Decision!.OccurredAt)
            .Select(r => r.BaseBranch)
            .FirstOrDefault(b => b is not null);
        return branch is null ? null : "origin/" + branch;
    }

    private string? _planHeldByDay;

    private void RefreshPlanViews()
    {
        var pending = Projects.Where(p => p.IsRegistered)
            .Select(p => _plans.Pending(p.Path) is { } plan ? CardFor(plan, p) : null)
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
                row.SetPlanNote(ticket is null ? "" : _planProblems.TryGetValue(PlanKey(project.Path, ticket.TicketId), out var problem) ? "plan · could not start: " + problem.Reason : ticket.Status switch
                {
                    PlanTicketStatus.Waiting => "plan · waits for " + string.Join(", ", ticket.WaitsFor),
                    PlanTicketStatus.Blocked => "plan · blocked: " + string.Join(", ", ticket.WaitsFor) + " will not be merged",
                    PlanTicketStatus.Ready => progress!.WaitsForStart ? "plan · starts when you start the plan" : "plan · starts next",
                    _ => "plan",
                });
                row.SetPlanWarning(ticket is { Status: PlanTicketStatus.Waiting }
                    ? $"Part of the plan: it waits for {string.Join(", ", ticket.WaitsFor)} to be merged. A run started now would not have that work to build on. "
                        + (progress!.WaitsForStart ? "Start plan starts it in its turn." : "The plan starts it in its turn.")
                    : "");
            }
        }

        if (SelectedProject is not { IsRegistered: true } selected || ProgressOf(selected) is not { IsActive: true } current)
        {
            (PlanTitle, PlanProgressText, PlanNextText, PlanWaitsForStart) = ("", "", "", false);
            _planHeldByDay = null;
            return;
        }

        PlanTitle = current.Plan.Proposed.Goal;
        PlanWaitsForStart = current.WaitsForStart;
        PlanProgressText = $"{current.Merged} of {current.Tickets.Count} merged · {current.SpentText}";

        string Ids(PlanTicketStatus status) => string.Join(", ", current.Tickets.Where(t => t.Status == status).Select(t => t.TicketId));
        var problems = current.Tickets.Where(t => _planProblems.ContainsKey(PlanKey(selected.Path, t.TicketId)))
            .Select(t => $"{t.TicketId} could not start: {_planProblems[PlanKey(selected.Path, t.TicketId)].Reason}").ToList();
        PlanNextText = string.Join(" · ", new[]
        {
            problems.Count > 0 ? string.Join("; ", problems) : null,
            current.Held(DefaultTicketBudget(selected)) is { } held ? "stopped: " + held : null,
            Ids(PlanTicketStatus.Ready).Length > 0 && _planHeldByDay is { } day ? "stopped: " + day : null,
            Ids(PlanTicketStatus.Running) is { Length: > 0 } running ? "running: " + running : null,
            Ids(PlanTicketStatus.NeedsYou) is { Length: > 0 } needs ? "waits for you: " + needs : null,
            Ids(PlanTicketStatus.Stuck) is { Length: > 0 } stuck ? "failed or stopped, yours to decide: " + stuck : null,
            Ids(PlanTicketStatus.Ready) is { Length: > 0 } ready ? (current.WaitsForStart ? "not started · Start plan starts: " : "starts next: ") + ready : null,
            current.WaitsForStart && Ids(PlanTicketStatus.Ready).Length == 0 ? "not started" : null,
            Ids(PlanTicketStatus.Waiting) is { Length: > 0 } waiting ? "waits for a merge: " + waiting : null,
            Ids(PlanTicketStatus.Blocked) is { Length: > 0 } blocked ? "blocked by a dropped ticket: " + blocked : null,
        }.Where(part => part is not null));
        if (Ids(PlanTicketStatus.Ready).Length == 0)
        {
            _planHeldByDay = null;
        }
    }
}
