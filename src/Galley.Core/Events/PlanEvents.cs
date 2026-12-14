namespace Galley.Core.Events;

// Plan events use the plan's id (e.g. "plan-20261122-201500-ab12") as their RunId: a plan is recorded in the
// same append-only log as runs, and everything about it (what was merged, what waits, what it cost) is derived.

/// <summary>One ticket of a plan, as the Assistant proposed it.</summary>
public sealed record PlanTicket
{
    /// <summary>A short name inside the plan (e.g. "api", "tests"), used by <see cref="DependsOn"/>; the ticket's id is given at approval.</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    /// <summary>3-6 yes/no checkable conditions of done.</summary>
    public IReadOnlyList<string> Intent { get; init; } = [];

    /// <summary>What to do and why, for the agent.</summary>
    public string? Description { get; init; }

    /// <summary>Keys of the tickets that must be merged before this one starts.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>"claude-code" or "cursor"; null = the project's agent.</summary>
    public string? Agent { get; init; }

    /// <summary>The agent profile its run is started with, if any.</summary>
    public string? Profile { get; init; }

    /// <summary>The model, with the effort where the agent takes one (e.g. "claude-opus-5-5@high"); null = the project's model.</summary>
    public string? Model { get; init; }

    /// <summary>The reviewer's model, or "off" for no review; null = the project's setting, else automatic.</summary>
    public string? Review { get; init; }

    /// <summary>What the run may spend in USD; null = the project's budget per run.</summary>
    public decimal? BudgetUsd { get; init; }

    /// <summary>The name the owner gave the ticket's branch; null = named by the project's pattern.</summary>
    public string? Branch { get; init; }

    /// <summary>The ticket is security-sensitive: written into its file, where the reviewer's checklist comes from.</summary>
    public bool Security { get; init; }
}

/// <summary>
/// The Assistant proposed how to do one piece of work: tickets, what waits for what, who does each, and what
/// the whole may cost. Nothing happens until the owner approves it. A later proposal for the same project
/// replaces an undecided earlier one.
/// </summary>
public sealed record WorkPlanProposed : RunEvent
{
    public required string ProjectPath { get; init; }

    /// <summary>What the owner asked for, in his words.</summary>
    public required string Goal { get; init; }

    /// <summary>Why this split and these agents, briefly.</summary>
    public string? Rationale { get; init; }

    /// <summary>What all the plan's runs together may spend.</summary>
    public required decimal BudgetUsd { get; init; }

    /// <summary>How many of the plan's runs may go on at once.</summary>
    public int MaxParallel { get; init; } = 3;

    public IReadOnlyList<PlanTicket> Tickets { get; init; } = [];

    /// <summary>
    /// Commands the plan's agents must be allowed to run that the project does not allow yet, as permission rules
    /// (e.g. "Bash(dotnet:*)"). Approving the plan adds them to the project's <c>allow</c> at once: the first ticket
    /// may need them already.
    /// </summary>
    public IReadOnlyList<string> Allow { get; init; } = [];

    /// <summary>The project's setup command as this plan's work defines it (e.g. "dotnet restore"); null = the plan says nothing about it.</summary>
    public string? Setup { get; init; }

    /// <summary>The project's check command as this plan's work defines it (e.g. "dotnet test"); null = the plan says nothing about it.</summary>
    public string? Check { get; init; }

    /// <summary>
    /// The key of the ticket that makes <see cref="Setup"/> and <see cref="Check"/> possible (a new project's
    /// skeleton): they are written to the project when it is merged. Null = when the plan is approved.
    /// </summary>
    public string? CommandsFrom { get; init; }

    /// <summary>The conversation with the Assistant it came from.</summary>
    public string? ConversationId { get; init; }

    public bool HasCommands => Setup is not null || Check is not null;
}

/// <summary>The owner approved or rejected a plan. Approving creates its tickets; no run starts until he starts the plan (<see cref="WorkPlanStarted"/>).</summary>
public sealed record WorkPlanDecided : RunEvent
{
    public required bool Approved { get; init; }
    public required string DecidedBy { get; init; }

    /// <summary>For an approved plan: the id each ticket got, by its key in the plan.</summary>
    public IReadOnlyDictionary<string, string> TicketIds { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// For an approved plan: its tickets as the owner approved them. He may change each ticket's model, review
    /// and budget before approving; the keys and their order are the proposal's. Null = as proposed.
    /// </summary>
    public IReadOnlyList<PlanTicket>? Tickets { get; init; }

    /// <summary>For an approved plan: the plan's budget as the owner approved it; null = as proposed.</summary>
    public decimal? BudgetUsd { get; init; }
}

/// <summary>The owner started an approved plan: from now on Galley starts its runs by itself, within the plan's budget.</summary>
public sealed record WorkPlanStarted : RunEvent
{
    public required string StartedBy { get; init; }
}

/// <summary>
/// The setup and check an approved plan named were written to the project (at the approval, or when the ticket
/// they wait for was merged). Recorded once per plan, so what the owner changes afterwards stays as he set it.
/// </summary>
public sealed record WorkPlanCommandsSet : RunEvent
{
    public string? Setup { get; init; }
    public string? Check { get; init; }
}

/// <summary>
/// The owner set a goal for a project: what its work is to reach and what all of it may cost. While it is active
/// the manager's plans for the project are approved without him (see <see cref="Planning.Goals"/>). The RunId is
/// the goal's id (e.g. "goal-20261214-201500-ab12").
/// </summary>
public sealed record GoalSet : RunEvent
{
    public required string ProjectPath { get; init; }

    /// <summary>What is to be reached, in the owner's words or as he approved them.</summary>
    public required string Text { get; init; }

    /// <summary>What all the project's runs may spend from now until the goal ends.</summary>
    public required decimal BudgetUsd { get; init; }

    public required string SetBy { get; init; }
}

/// <summary>A goal ended: reached (the manager says so, with its account), out of budget, or ended by the owner.</summary>
/// <summary>
/// The manager says the goal (RunId) is reached. That is a claim, not the end: an acceptance check in a conversation
/// of its own, which built none of it, reads the goal, the brief and the code and gives the verdict.
/// </summary>
public sealed record GoalClaimed : RunEvent
{
    /// <summary>The manager's account of what was built and checked.</summary>
    public required string Summary { get; init; }

    public required string ClaimedBy { get; init; }
}

/// <summary>The acceptance check did not find the goal (RunId) reached: what is missing goes back to the manager as work to plan.</summary>
public sealed record GoalClaimRefused : RunEvent
{
    /// <summary>One line per point of the goal that does not hold: what is missing and where it was looked for.</summary>
    public IReadOnlyList<string> Missing { get; init; } = [];

    public string? Summary { get; init; }
}

public sealed record GoalEnded : RunEvent
{
    public required bool Reached { get; init; }

    /// <summary>The manager's account of what was built and checked, or why it ended.</summary>
    public string? Summary { get; init; }

    public required string EndedBy { get; init; }
}

/// <summary>The owner called an approved plan off: no more of its runs start; running ones finish, its tickets stay in the backlog.</summary>
public sealed record WorkPlanCancelled : RunEvent
{
    public required string CancelledBy { get; init; }
}
