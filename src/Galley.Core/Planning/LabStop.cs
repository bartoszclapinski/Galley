namespace Galley.Core.Planning;

/// <summary>
/// The lab stopped: a project that works by itself (a started plan, or a goal) has nothing running and cannot go on
/// until the owner does something. The app tells him outside its window (see the desktop's attention code), because
/// unattended work he has to watch is not unattended.
/// </summary>
public static class LabStop
{
    /// <summary>How long a stop must stand before the owner is told: the manager settles most of them within minutes.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(5);

    /// <summary>
    /// What the owner must do for the project to go on, or null while it works, can go on by itself (a ticket ready to
    /// start, a usage limit that renews, checks still running on GitHub), or was never left to itself.
    /// </summary>
    /// <param name="plan">The project's approved plan, if any.</param>
    /// <param name="goalActive">The project has an active goal.</param>
    /// <param name="planWaitsForOwner">A plan proposed under the goal was not approved by it (its card says why) and waits for the owner.</param>
    /// <param name="anythingRunning">A run of the project is going.</param>
    /// <param name="managerOn">"Assistant as manager" is on: without it nobody plans towards a goal.</param>
    /// <param name="stillChecked">Tickets whose pull request GitHub is still checking: not the owner's yet.</param>
    /// <param name="heldByDay">The plan's ticket today's budget holds, as the queue describes it; null when none.</param>
    /// <param name="goalNote">Why the goal itself waits for the owner (its acceptance is disputed or gave no verdict); null when it does not.</param>
    public static string? Reason(WorkPlanProgress? plan, bool goalActive, bool planWaitsForOwner, bool anythingRunning, bool managerOn,
        decimal defaultTicketBudget, IReadOnlySet<string> stillChecked, string? heldByDay, string? goalNote = null)
    {
        if (anythingRunning)
        {
            return null;
        }

        if (plan is { IsActive: true, WaitsForStart: false })
        {
            if (plan.Held(defaultTicketBudget) is { } held)
            {
                return held;
            }

            string Ids(PlanTicketStatus status) => string.Join(", ", plan.Tickets.Where(t => t.Status == status && !stillChecked.Contains(t.TicketId)).Select(t => t.TicketId));
            var parts = new[]
            {
                Ids(PlanTicketStatus.NeedsYou) is { Length: > 0 } needs ? needs + " waits for your decision" : null,
                Ids(PlanTicketStatus.Stuck) is { Length: > 0 } stuck ? stuck + " failed or stopped and is yours to decide" : null,
            }.Where(p => p is not null).ToList();
            return parts.Count > 0 ? string.Join("; ", parts)
                : heldByDay is not null && plan.Tickets.Any(t => t.Status == PlanTicketStatus.Ready) ? "today's budget holds the plan: " + heldByDay.TrimEnd('.', ' ')
                : null;
        }

        if (!goalActive)
        {
            return null;
        }

        return goalNote is not null ? goalNote
            : planWaitsForOwner ? "the goal's next plan was not approved for you and waits for your approval"
            : !managerOn ? "it has a goal, but \"Assistant as manager\" is off: nobody plans the next step"
            : null;
    }
}
