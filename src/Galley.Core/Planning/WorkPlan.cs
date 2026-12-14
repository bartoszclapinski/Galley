using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Runs;

namespace Galley.Core.Planning;

/// <summary>A plan as derived from its events.</summary>
public sealed record WorkPlanState(WorkPlanProposed Proposed, WorkPlanDecided? Decision, WorkPlanCancelled? Cancelled, bool Superseded, WorkPlanStarted? Started = null)
{
    /// <summary>The plan's setup and check were written to the project (<see cref="WorkPlanCommandsSet"/>).</summary>
    public bool CommandsSet { get; init; }

    /// <summary>Approved, with a setup or check that is not in the project yet.</summary>
    public bool CommandsWait => IsApproved && Proposed.HasCommands && !CommandsSet;

    public string Id => Proposed.RunId;

    /// <summary>Waits for the owner's decision (and was not replaced by a newer proposal).</summary>
    public bool IsPending => Decision is null && !Superseded;

    /// <summary>Approved and not called off: its tickets exist. Runs start only once it is also started.</summary>
    public bool IsApproved => Decision is { Approved: true } && Cancelled is null;

    /// <summary>Approved and started by the owner: Galley may start its runs.</summary>
    public bool IsStarted => IsApproved && Started is not null;

    /// <summary>The ticket id of a plan ticket (known once the plan is approved).</summary>
    public string? TicketIdOf(string key) => Decision?.TicketIds.GetValueOrDefault(key);
}

/// <summary>Plans as derived from the event log.</summary>
public sealed class WorkPlanProjection
{
    private readonly Dictionary<string, WorkPlanState> _plans = [];
    private readonly List<string> _order = [];

    public IReadOnlyList<WorkPlanState> Plans => _order.Select(id => _plans[id]).ToList();

    private readonly List<GoalState> _goals = [];

    public IReadOnlyList<GoalState> AllGoals => _goals;

    /// <summary>The project's active goal, if it has one.</summary>
    public GoalState? Goal(string projectPath) => _goals.LastOrDefault(g => g.IsActive && ProjectPaths.Same(g.Set.ProjectPath, projectPath));


    public WorkPlanState? Find(string planId) => _plans.GetValueOrDefault(planId);

    public void Apply(StoredEvent stored)
    {
        switch (stored.Event)
        {
            case WorkPlanProposed proposed:
                // A new proposal for the project replaces the ones still waiting: the owner asked for changes.
                foreach (var id in _order.Where(id => _plans[id].IsPending && ProjectPaths.Same(_plans[id].Proposed.ProjectPath, proposed.ProjectPath)).ToList())
                {
                    _plans[id] = _plans[id] with { Superseded = true };
                }

                _plans[proposed.RunId] = new WorkPlanState(proposed, null, null, false);
                _order.Add(proposed.RunId);
                break;
            case WorkPlanDecided decided when _plans.TryGetValue(decided.RunId, out var plan) && plan.Decision is null:
                // What the owner approved is the plan from then on: he may have changed models, review and budgets.
                var sameTickets = decided.Tickets is { } approved && approved.Select(t => t.Key).SequenceEqual(plan.Proposed.Tickets.Select(t => t.Key));
                _plans[decided.RunId] = plan with
                {
                    Decision = decided,
                    Proposed = decided.Approved
                        ? plan.Proposed with { Tickets = sameTickets ? decided.Tickets! : plan.Proposed.Tickets, BudgetUsd = decided.BudgetUsd ?? plan.Proposed.BudgetUsd }
                        : plan.Proposed,
                };
                break;
            case WorkPlanStarted started when _plans.TryGetValue(started.RunId, out var plan) && plan is { IsApproved: true, Started: null }:
                _plans[started.RunId] = plan with { Started = started };
                break;
            case GoalSet goal:
                // One goal per project: a new one takes the place of the one before it.
                _goals.RemoveAll(g => g.IsActive && ProjectPaths.Same(g.Set.ProjectPath, goal.ProjectPath));
                _goals.Add(new GoalState(goal, null));
                break;
            case GoalEnded ended when _goals.FindIndex(g => g.Id == ended.RunId && g.IsActive) is >= 0 and var at:
                _goals[at] = _goals[at] with { Ended = ended, Claim = null };
                break;
            case GoalClaimed claimed when _goals.FindIndex(g => g.Id == claimed.RunId && g.IsActive) is >= 0 and var at:
                _goals[at] = _goals[at] with { Claim = claimed, Claims = _goals[at].Claims + 1 };
                break;
            case GoalClaimRefused refused when _goals.FindIndex(g => g.Id == refused.RunId && g is { IsActive: true, Claim: not null }) is >= 0 and var at:
                _goals[at] = _goals[at] with { Claim = null, Refusals = [.. _goals[at].Refusals, refused] };
                break;
            case WorkPlanCommandsSet set when _plans.TryGetValue(set.RunId, out var plan):
                _plans[set.RunId] = plan with { CommandsSet = true };
                break;
            case WorkPlanCancelled cancelled when _plans.TryGetValue(cancelled.RunId, out var plan) && plan.Cancelled is null:
                _plans[cancelled.RunId] = plan with { Cancelled = cancelled };
                break;
        }
    }

    /// <summary>The proposal that waits for the owner in a project, if any.</summary>
    public WorkPlanState? Pending(string projectPath) =>
        Plans.LastOrDefault(p => p.IsPending && ProjectPaths.Same(p.Proposed.ProjectPath, projectPath));

    /// <summary>The project's latest approved plan that was not called off (it may be finished: see <see cref="WorkPlanProgress.IsFinished"/>).</summary>
    public WorkPlanState? Approved(string projectPath) =>
        Plans.LastOrDefault(p => p.IsApproved && ProjectPaths.Same(p.Proposed.ProjectPath, projectPath));
}

public enum PlanTicketStatus
{
    /// <summary>A ticket it depends on is not merged yet.</summary>
    Waiting,

    /// <summary>Nothing holds it: it starts when a slot and the budget allow.</summary>
    Ready,
    Running,

    /// <summary>Finished or in a pull request: the owner decides.</summary>
    NeedsYou,

    /// <summary>Its run failed, was stopped after the plan was started, or lost its process: the owner decides what next.</summary>
    Stuck,
    Done,
    Dropped,

    /// <summary>A ticket it depends on was dropped, so it cannot start as planned.</summary>
    Blocked,
}

public sealed record PlanTicketProgress(PlanTicket Ticket, string TicketId, PlanTicketStatus Status, decimal SpentUsd, IReadOnlyList<string> WaitsFor)
{
    /// <summary>
    /// For a ticket without an amount of its own that may start now: what the plan gives its run, a share of what
    /// is left of the plan's budget (see <see cref="WorkPlanProgress.Startable"/>). Null for every other ticket.
    /// </summary>
    public decimal? GrantUsd { get; init; }
}

/// <summary>Where an approved plan stands, worked out from the project's tickets and runs. Nothing here is stored.</summary>
public sealed record WorkPlanProgress(WorkPlanState Plan, IReadOnlyList<PlanTicketProgress> Tickets, decimal SpentUsd, decimal ReservedUsd)
{
    public int Merged => Tickets.Count(t => t.Status == PlanTicketStatus.Done);

    /// <summary>Every ticket is merged or dropped (or cannot start because of a dropped one): the plan has nothing left to start.</summary>
    public bool IsFinished => Tickets.All(t => t.Status is PlanTicketStatus.Done or PlanTicketStatus.Dropped or PlanTicketStatus.Blocked);

    /// <summary>
    /// The plan's setup and check are due now: it named some, they are not written yet, and the ticket they wait
    /// for is merged (or they wait for none).
    /// </summary>
    public bool CommandsDue => Plan.CommandsWait
        && (Plan.Proposed.CommandsFrom is not { } key || Tickets.Any(t => t.Ticket.Key == key && t.Status == PlanTicketStatus.Done));

    /// <summary>The plan is in progress: approved, not called off, with tickets left to do (whether or not it was started yet).</summary>
    public bool IsActive => Plan.IsApproved && !IsFinished;

    /// <summary>Approved, but the owner has not started it: nothing runs.</summary>
    public bool WaitsForStart => IsActive && !Plan.IsStarted;

    /// <summary>The owner approved it with a budget of 0: no limit for the plan as a whole (each run keeps its own amount, if it has one).</summary>
    public bool HasNoLimit => Plan.Proposed.BudgetUsd == 0;

    /// <summary>"$1.20 of $9.00 spent", or "$1.20 spent · no limit".</summary>
    public string SpentText => HasNoLimit
        ? FormattableString.Invariant($"${SpentUsd:0.00} spent · no limit")
        : FormattableString.Invariant($"${SpentUsd:0.00} of ${Plan.Proposed.BudgetUsd:0.00} spent");

    public static WorkPlanProgress Of(
        WorkPlanState plan, IReadOnlyList<PlanItem> projectItems, IEnumerable<RunSummary> projectRuns, Func<RunSummary, bool> isHostAlive, decimal defaultTicketBudget)
    {
        var approvedAt = plan.Decision?.OccurredAt ?? DateTimeOffset.MaxValue;
        var runs = projectRuns.Where(r => r.EvaluationId is null && r.StartedAt >= approvedAt).ToList();
        var status = new Dictionary<string, PlanTicketStatus>();

        // In the plan's order a ticket's dependencies come first (the proposal is checked for that), so one pass is enough.
        var tickets = new List<PlanTicketProgress>();
        foreach (var ticket in plan.Proposed.Tickets)
        {
            var id = plan.TicketIdOf(ticket.Key) ?? ticket.Key;
            var item = projectItems.FirstOrDefault(i => string.Equals(i.TicketId, id, StringComparison.OrdinalIgnoreCase));
            var dependencies = ticket.DependsOn.Select(key => (Key: key, Status: status.GetValueOrDefault(key, PlanTicketStatus.Dropped))).ToList();
            var waitsFor = dependencies.Where(d => d.Status != PlanTicketStatus.Done).Select(d => plan.TicketIdOf(d.Key) ?? d.Key).ToList();
            // Stopped before the plan was started (a start by hand, out of order): as if it had not run. The plan starts
            // it again in its turn, on the base as it is then. A run stopped after the start stays the owner's to decide.
            var again = item is { State: TicketState.Stopped } && (plan.Started is not { } go || item.LatestRun?.FinishedAt is not { } stopped || stopped < go.OccurredAt);

            // Failed because the agent's usage limit ran out, before any pull request: the work did not fail, the
            // limit did. The plan starts it again when the window renews (the start itself waits for that), but only
            // a plan with a budget: without one nothing would bound the repeats (the owner's decision of 2026-12-14).
            again |= item is { State: TicketState.Failed, PullRequestNumber: null, LatestRun.HitUsageLimit: true } && plan.Proposed.BudgetUsd > 0;
            var state = again ? TicketState.Planned : item?.State;
            var now = state switch
            {
                null => PlanTicketStatus.Dropped, // its file is gone and it never ran
                TicketState.Done => PlanTicketStatus.Done,
                TicketState.Dropped => PlanTicketStatus.Dropped,
                TicketState.Running => PlanTicketStatus.Running,
                TicketState.NeedsYou or TicketState.InReview => PlanTicketStatus.NeedsYou,
                TicketState.Failed or TicketState.Stopped or TicketState.Abandoned => PlanTicketStatus.Stuck,
                _ => dependencies.Any(d => d.Status is PlanTicketStatus.Dropped or PlanTicketStatus.Blocked) ? PlanTicketStatus.Blocked
                    : waitsFor.Count > 0 ? PlanTicketStatus.Waiting
                    : PlanTicketStatus.Ready,
            };
            status[ticket.Key] = now;
            tickets.Add(new PlanTicketProgress(ticket, id, now, runs.Where(r => r.TicketId == id).Sum(r => r.CostOrEstimateUsd(isHostAlive)), waitsFor));
        }

        var ids = tickets.Select(t => t.TicketId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reserved = runs
            .Where(r => ids.Contains(r.TicketId) && r.Status == RunStatus.Running && isHostAlive(r))
            .Sum(r => Math.Max(0, (r.BudgetUsd ?? tickets.First(t => t.TicketId.Equals(r.TicketId, StringComparison.OrdinalIgnoreCase)).Ticket.BudgetUsd ?? defaultTicketBudget) - (r.CostUsd ?? 0)));
        return new WorkPlanProgress(plan, tickets, tickets.Sum(t => t.SpentUsd), reserved);
    }

    /// <summary>The least a run is started with: below it nothing useful gets done.</summary>
    public const decimal SmallestGrantUsd = 0.05m;

    /// <summary>
    /// The tickets to start now: ready ones in the plan's order, as many as the free slots and the plan's budget
    /// allow. <paramref name="starting"/> are tickets already being started (their run is not in the log yet);
    /// <paramref name="startingAmounts"/> says what those were given, where it is known.
    /// A ticket without an amount of its own is held to the plan's budget all the same: it is given a share of
    /// what is left of the plan (<see cref="PlanTicketProgress.GrantUsd"/>), an equal one among the tickets
    /// without amounts that have not run yet, so the plan as a whole stays within what the owner approved.
    /// </summary>
    public IReadOnlyList<PlanTicketProgress> Startable(
        decimal defaultTicketBudget, IReadOnlyCollection<string>? starting = null, IReadOnlyDictionary<string, decimal>? startingAmounts = null,
        IReadOnlyCollection<string>? skip = null)
    {
        if (!IsActive || !Plan.IsStarted)
        {
            return [];
        }

        starting ??= [];
        decimal Own(PlanTicketProgress t) => t.Ticket.BudgetUsd ?? defaultTicketBudget;
        var slots = Plan.Proposed.MaxParallel - Tickets.Count(t => t.Status == PlanTicketStatus.Running) - starting.Count;
        var left = HasNoLimit ? decimal.MaxValue : Plan.Proposed.BudgetUsd - SpentUsd - ReservedUsd
            - Tickets.Where(t => starting.Contains(t.TicketId)).Sum(t => startingAmounts?.GetValueOrDefault(t.TicketId) is > 0 and var given ? given : Own(t));

        // What is left after the tickets with amounts of their own that still have to run, shared among those without.
        var notRun = Tickets.Where(t => t.Status is PlanTicketStatus.Ready or PlanTicketStatus.Waiting && !starting.Contains(t.TicketId)).ToList();
        var withoutAmount = notRun.Count(t => Own(t) == 0);
        var share = withoutAmount == 0 || HasNoLimit ? 0 : Math.Floor(Math.Max(0, left - notRun.Sum(Own)) / withoutAmount * 100) / 100;

        var picked = new List<PlanTicketProgress>();
        // A ticket in skip could not be started a moment ago: it is passed over, and takes no slot and no budget meanwhile.
        foreach (var ticket in Tickets.Where(t => t.Status == PlanTicketStatus.Ready && !starting.Contains(t.TicketId) && skip?.Contains(t.TicketId) != true))
        {
            var own = Own(ticket);
            if (HasNoLimit)
            {
                // No plan budget to share: a ticket without an amount runs without one, like any run with no limit.
                if (picked.Count >= slots)
                {
                    break;
                }

                picked.Add(ticket);
                continue;
            }

            var budget = own == 0 ? share : own;
            if (picked.Count >= slots || budget > left || budget < SmallestGrantUsd)
            {
                break; // in order: a later ticket does not jump ahead of one the budget cannot cover
            }

            picked.Add(own == 0 ? ticket with { GrantUsd = budget } : ticket);
            left -= budget;
        }

        return picked;
    }

    /// <summary>Why nothing more starts although a ticket is ready, or null.</summary>
    public string? Held(decimal defaultTicketBudget)
    {
        var ready = Tickets.FirstOrDefault(t => t.Status == PlanTicketStatus.Ready);
        if (!IsActive || !Plan.IsStarted || ready is null || HasNoLimit)
        {
            return null;
        }

        var budget = ready.Ticket.BudgetUsd ?? defaultTicketBudget;
        if (budget == 0)
        {
            // It has no amount of its own, so it would get a share of what is left of the plan: is there one?
            return Startable(defaultTicketBudget).Count == 0 && Tickets.Count(t => t.Status == PlanTicketStatus.Running) < Plan.Proposed.MaxParallel
                ? FormattableString.Invariant($"the plan's budget (${Plan.Proposed.BudgetUsd:0.00}) is used up: ${SpentUsd:0.00} spent, ${ReservedUsd:0.00} held by running work")
                : null;
        }

        return budget > Plan.Proposed.BudgetUsd - SpentUsd - ReservedUsd
            ? FormattableString.Invariant($"the plan's budget (${Plan.Proposed.BudgetUsd:0.00}) does not cover {ready.TicketId}: ${SpentUsd:0.00} spent, ${ReservedUsd:0.00} held by running work, and it may spend ${budget:0.00}")
            : null;
    }
}

/// <summary>Checks a proposal before it is recorded, so a plan that cannot be carried out never reaches the owner.</summary>
public static class WorkPlanRules
{
    public const int MaxTickets = 12;

    /// <summary>A shell tool and what it may run, e.g. Bash(dotnet:*): never everything, never another tool.</summary>
    private static readonly System.Text.RegularExpressions.Regex AllowRuleShape = new(@"^(Bash|PowerShell)\((?!\*)[^()]+\)$");

    /// <summary>What is wrong with the proposal (one line each); empty when it can be carried out.</summary>
    /// <param name="byOwner">
    /// The plan as the owner approves it: he may leave its budget at 0, no limit (his decision of 2026-11-24). The
    /// Assistant may not: a limit is never zeroed by an agent.
    /// </param>
    public static IReadOnlyList<string> Problems(WorkPlanProposed plan, bool byOwner = false)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(plan.Goal))
        {
            problems.Add("the goal is empty");
        }

        if (plan.Tickets.Count is 0 or > MaxTickets)
        {
            problems.Add($"a plan has 1 to {MaxTickets} tickets (this one has {plan.Tickets.Count})");
        }

        if (plan.BudgetUsd < 0 || (plan.BudgetUsd == 0 && !byOwner))
        {
            problems.Add(byOwner ? "the plan's budget must be 0 (no limit) or a positive amount in USD" : "the plan's budget must be a positive amount in USD");
        }

        if (plan.MaxParallel is < 1 or > 8)
        {
            problems.Add("runs at once must be between 1 and 8");
        }

        foreach (var rule in plan.Allow.Where(r => !AllowRuleShape.IsMatch(r)))
        {
            problems.Add($"allow rule '{rule}' is not a command rule: write the tool and the command it may run, e.g. Bash(dotnet:*), never a bare * and never a tool name alone");
        }

        if (plan.CommandsFrom is { } from && plan.Tickets.All(t => t.Key != from))
        {
            problems.Add($"commands_from names '{from}', which is not a ticket of the plan");
        }

        if (plan.CommandsFrom is not null && !plan.HasCommands)
        {
            problems.Add("commands_from is given but neither setup nor check");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ticket in plan.Tickets)
        {
            if (string.IsNullOrWhiteSpace(ticket.Key) || !seen.Add(ticket.Key))
            {
                problems.Add($"ticket key '{ticket.Key}' is empty or used twice");
                continue;
            }

            if (string.IsNullOrWhiteSpace(ticket.Title))
            {
                problems.Add($"ticket '{ticket.Key}' has no title");
            }

            if (ticket.Intent.Count(l => !string.IsNullOrWhiteSpace(l)) == 0)
            {
                problems.Add($"ticket '{ticket.Key}' has no intent lines");
            }

            if (ticket.BudgetUsd is <= 0)
            {
                problems.Add($"ticket '{ticket.Key}' has a budget that is not positive");
            }

            if (ticket.Security && string.Equals(ticket.Review, Review.IntentReview.Off, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"ticket '{ticket.Key}' is security-sensitive and has its review off: the security checklist is the reviewer's, so give it a reviewer");
            }

            if (ticket.Agent is { } agent && !Agents.AgentNames.All.Contains(agent))
            {
                problems.Add($"ticket '{ticket.Key}' names an unknown agent '{agent}' (known: {string.Join(", ", Agents.AgentNames.All)})");
            }

            // A dependency must be an earlier ticket: that also rules out cycles.
            foreach (var dependency in ticket.DependsOn.Where(d => d == ticket.Key || !seen.Contains(d)))
            {
                problems.Add($"ticket '{ticket.Key}' depends on '{dependency}', which is not an earlier ticket of the plan (list tickets so that dependencies come first)");
            }
        }

        var perTicket = plan.Tickets.Where(t => t.BudgetUsd is not null).Sum(t => t.BudgetUsd!.Value);
        if (plan.BudgetUsd > 0 && perTicket > plan.BudgetUsd)
        {
            problems.Add(FormattableString.Invariant($"the tickets' budgets add up to ${perTicket:0.00}, more than the plan's budget ${plan.BudgetUsd:0.00}"));
        }

        return problems;
    }
}
