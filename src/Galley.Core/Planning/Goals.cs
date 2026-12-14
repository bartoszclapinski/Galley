using System.Globalization;
using Galley.Core.Assistant;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Runs;

namespace Galley.Core.Planning;

/// <summary>A project's goal as derived from its events.</summary>
public sealed record GoalState(GoalSet Set, GoalEnded? Ended)
{
    public string Id => Set.RunId;
    public bool IsActive => Ended is null;

    /// <summary>The manager's claim that the goal is reached, while the acceptance check has not answered it.</summary>
    public GoalClaimed? Claim { get; init; }

    /// <summary>How many times it was claimed reached (each claim gets its own acceptance check).</summary>
    public int Claims { get; init; }

    /// <summary>The claims the acceptance check refused, oldest first.</summary>
    public IReadOnlyList<GoalClaimRefused> Refusals { get; init; } = [];

    /// <summary>
    /// Refused <see cref="Goals.MaxRefusals"/> times: the manager and the acceptance check do not agree, and paying for
    /// another round of the same argument is not theirs to decide. Nothing more is planned or claimed until the owner acts.
    /// </summary>
    public bool IsDisputed => IsActive && Refusals.Count >= Goals.MaxRefusals;
}

/// <summary>
/// A goal is the owner's standing word for a project: what the work is to reach and what all of it may cost.
/// While one is active the manager plans on its own: when a plan is finished Galley wakes it to propose the next
/// one, and a plan it proposes is approved without the owner as long as it stays inside the goal
/// (<see cref="Refusal"/>). The goal ends when the manager says it is reached, when its budget is used up, or
/// when the owner ends it. Everything a plan's runs are held to (the merge gate, the round limit, the day's
/// budget) holds as before.
/// </summary>
public static class Goals
{
    /// <summary>What the project's runs spent since the goal was set, counting an estimate for runs that report no cost.</summary>
    public static decimal SpentUsd(GoalState goal, IEnumerable<RunSummary> projectRuns, Func<RunSummary, bool> isHostAlive) =>
        projectRuns.Where(r => r.StartedAt >= goal.Set.OccurredAt).Sum(r => r.CostOrEstimateUsd(isHostAlive));

    public static decimal LeftUsd(GoalState goal, decimal spentUsd) => Math.Max(0, goal.Set.BudgetUsd - spentUsd);

    /// <summary>
    /// Why a proposed plan is not approved under the goal and waits for the owner instead, or null when it is.
    /// Only the manager's own proposals count (a plan the owner asked for in his conversation is his to approve),
    /// only with a budget that fits what is left, and never one that asks for new commands: what agents may run
    /// is a permission, and permissions are the owner's.
    /// </summary>
    public static string? Refusal(GoalState goal, decimal spentUsd, WorkPlanProposed plan) =>
        !goal.IsActive ? "the goal has ended"
        : plan.ConversationId is not { } conversation || !Delegation.IsManager(conversation) ? "it was not proposed by the manager for the goal"
        : plan.Allow.Count > 0 ? $"it asks to let agents run {string.Join(", ", plan.Allow)}: new permissions are the owner's"
        : plan.BudgetUsd <= 0 ? "it has no budget"
        : plan.BudgetUsd > LeftUsd(goal, spentUsd) ? string.Create(CultureInfo.InvariantCulture, $"its budget (${plan.BudgetUsd:0.00}) is more than is left of the goal (${LeftUsd(goal, spentUsd):0.00})")
        : WorkPlanRules.Problems(plan) is { Count: > 0 } problems ? string.Join("; ", problems)
        : null;

    /// <summary>
    /// The key the wake for a goal's next plan is remembered under: once per finished plan (or once at the start),
    /// and once more after each claim the acceptance check refused.
    /// </summary>
    public static string WakeKey(GoalState goal, WorkPlanState? lastPlan) =>
        $"goal:{goal.Id}:{lastPlan?.Id ?? "start"}" + (goal.Refusals.Count > 0 ? $":refused{goal.Refusals.Count}" : "");

    /// <summary>How many refused claims a goal may have before it is the owner's to decide.</summary>
    public const int MaxRefusals = 3;

    public const string AcceptancePrefix = "acceptance-";

    /// <summary>The acceptance check's conversation: a new one per claim, so it starts from nothing the manager said.</summary>
    public static string AcceptanceConversationId(GoalState goal) => $"{AcceptancePrefix}{goal.Id}-{goal.Claims}";

    public static bool IsAcceptance(string conversationId) => conversationId.StartsWith(AcceptancePrefix, StringComparison.Ordinal);

    /// <summary>The key a claim's acceptance check is remembered under: started once per claim.</summary>
    public static string AcceptanceKey(GoalState goal) => $"accept:{goal.Id}:{goal.Claims}";

    /// <summary>What Galley says to the acceptance check of a claimed goal.</summary>
    public static string AcceptanceMessage(string projectName, GoalState goal) => $"""
        (Galley wrote this by itself, not the owner.)
        You are the acceptance check for the goal of {projectName}. You built none of it and planned none of it.
        The goal the owner approved: {goal.Set.Text.Trim()}
        The manager of his agents says it is reached. Its account: {goal.Claim?.Summary.Trim()}

        That account is a claim, not evidence. Read the project's brief and instructions and the code as it is now on
        the base branch. Split the goal, and what the brief demands for it, into its points. For each point find where
        the code does it and what shows that it works (a test, the project's check, a command's output you can read).
        Look for what is claimed but missing, done halfway, done but never reached from where a user starts, and for
        tests that pass without testing the point. You only read: change nothing, start nothing, propose no plan.

        Then call accept_goal once. reached true only when every point holds, with a summary of what you checked and
        where. Otherwise reached false, with one line in `missing` per point that does not hold: what is missing or
        wrong, and where you looked. Do not pass a goal because most of it is there.
        """;

    /// <summary>What Galley says when it wakes the manager to go on with a goal.</summary>
    public static string WakeMessage(string projectName, GoalState goal, decimal spentUsd, WorkPlanProgress? lastPlan, GalleyConfig config)
    {
        var before = lastPlan is null
            ? "No plan has run for it yet."
            : $"The plan \"{lastPlan.Plan.Proposed.Goal}\" has nothing left to start: {lastPlan.Merged} of {lastPlan.Tickets.Count} tickets merged"
              + (lastPlan.Tickets.Where(t => t.Status is PlanTicketStatus.Dropped or PlanTicketStatus.Blocked).Select(t => t.TicketId).ToList() is { Count: > 0 } lost
                  ? $" ({string.Join(", ", lost)} dropped or blocked)." : ".");
        var refused = goal.Refusals.Count == 0 ? "" : $"""

            You said the goal was reached. The acceptance check, which reads the code without your account of it, refused that
            ({goal.Refusals.Count} of {MaxRefusals} times; after the last one the owner decides). It found missing:
            {string.Join("\n", goal.Refusals[^1].Missing.Select(m => "- " + m))}
            Check each of these in the code. Plan what is really missing; where the check is wrong, say why in your next
            goal_reached summary, with the file that shows it.
            """;
        return string.Create(CultureInfo.InvariantCulture, $"""
            (Galley wrote this by itself, not the owner: he made you the manager of his agents and set a goal.)
            {projectName} has a goal: {goal.Set.Text.Trim()}
            ${spentUsd:0.00} of its ${goal.Set.BudgetUsd:0.00} is spent. {before}{refused}

            Read the project (its brief and instructions, galley_overview, the code as it is now), then do one of two things:
            - There is work left: propose the next plan with propose_plan, the next step towards the goal and no more
              than about eight tickets, with a budget that fits what is left of the goal. Galley approves and starts it
              without the owner. A plan that names new commands for agents (allow) waits for the owner instead, so
              name them only when a ticket cannot do without.
            - Nothing is left: check the whole against the goal and the brief first, point by point, from the code and
              not from the tickets' titles. Anything missing or wrong is work left: plan it. Only when every point holds,
              call goal_reached with a summary: what was built, what was checked and how, and what the owner should
              look at himself. That is a claim: an acceptance check that built none of it then reads the code, and the
              goal ends only when it agrees.
            When you can do neither (the brief does not say what comes next, a decision is the owner's), propose nothing
            and say exactly what he has to decide: the work stops until he answers.
            {Delegation.Describe(config)}
            """);
    }
}
