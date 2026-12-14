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

    /// <summary>The key the wake for a goal's next plan is remembered under: once per finished plan (or once at the start).</summary>
    public static string WakeKey(GoalState goal, WorkPlanState? lastPlan) => $"goal:{goal.Id}:{lastPlan?.Id ?? "start"}";

    /// <summary>What Galley says when it wakes the manager to go on with a goal.</summary>
    public static string WakeMessage(string projectName, GoalState goal, decimal spentUsd, WorkPlanProgress? lastPlan, GalleyConfig config)
    {
        var before = lastPlan is null
            ? "No plan has run for it yet."
            : $"The plan \"{lastPlan.Plan.Proposed.Goal}\" has nothing left to start: {lastPlan.Merged} of {lastPlan.Tickets.Count} tickets merged"
              + (lastPlan.Tickets.Where(t => t.Status is PlanTicketStatus.Dropped or PlanTicketStatus.Blocked).Select(t => t.TicketId).ToList() is { Count: > 0 } lost
                  ? $" ({string.Join(", ", lost)} dropped or blocked)." : ".");
        return string.Create(CultureInfo.InvariantCulture, $"""
            (Galley wrote this by itself, not the owner: he made you the manager of his agents and set a goal.)
            {projectName} has a goal: {goal.Set.Text.Trim()}
            ${spentUsd:0.00} of its ${goal.Set.BudgetUsd:0.00} is spent. {before}

            Read the project (its brief and instructions, galley_overview, the code as it is now), then do one of two things:
            - There is work left: propose the next plan with propose_plan, the next step towards the goal and no more
              than about eight tickets, with a budget that fits what is left of the goal. Galley approves and starts it
              without the owner. A plan that names new commands for agents (allow) waits for the owner instead, so
              name them only when a ticket cannot do without.
            - Nothing is left: check the whole against the goal and the brief first, point by point, from the code and
              not from the tickets' titles. Anything missing or wrong is work left: plan it. Only when every point holds,
              call goal_reached with a summary: what was built, what was checked and how, and what the owner should
              look at himself.
            When you can do neither (the brief does not say what comes next, a decision is the owner's), propose nothing
            and say exactly what he has to decide: the work stops until he answers.
            {Delegation.Describe(config)}
            """);
    }
}
