using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Retro;

/// <summary>
/// The lab reviewing itself: after a plan a retro runs without the owner, and what it proposes is applied without
/// him where that cannot weaken a guard. The rest waits for him on the Retro screen, as every proposal did before.
/// </summary>
public static class LabReview
{
    /// <summary>
    /// A proposal Galley applies on its own. Only with evidence from at least two runs, and only two kinds:
    /// a change to the project's instructions (it becomes a ticket, done by an agent, reviewed, and merged through
    /// the merge gate like any other work, so it can be read and reverted as a commit), and which agent or model
    /// does the work. Everything else is the owner's: what agents may run, budgets and limits, the reviewer (a
    /// weaker one is a weaker guard), the commands Galley runs on his machine, and changes to the process.
    /// </summary>
    public static bool AppliesAlone(RetroProposal proposal) => !proposal.WeakEvidence && proposal switch
    {
        { Layer: ProposalLayer.Instructions } => true,
        { Layer: ProposalLayer.Settings, Setting: { Key: "model" or "agent", Op: "set" } } => true,
        _ => false,
    };

    /// <summary>
    /// A retro is due for a finished plan: runs ended since the last retro began, and none is running. The last
    /// retro's start is compared, not its end, so a retro that failed is not started again over the same runs.
    /// </summary>
    public static bool Due(IEnumerable<RunSummary> projectRuns, RetroSummary? latest) =>
        latest is not { IsRunning: true }
        && projectRuns.Any(r => r.Status != RunStatus.Running && r.EvaluationId is null && (latest is null || (r.FinishedAt ?? r.StartedAt) > latest.StartedAt));
}
