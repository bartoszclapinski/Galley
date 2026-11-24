namespace Galley.Core.Events;

// Held work uses the hold's id (e.g. "hold-20261124-101500-ab12") as its RunId: it is recorded in the same
// append-only log as runs, but it is not a run; it becomes one (or a retro, an evaluation) when it is released.

/// <summary>
/// The owner asked for work that today's budget does not cover. It is not refused and not lost: it waits, and
/// starts when the owner resumes it (never by itself, not even on a new day).
/// </summary>
public sealed record WorkHeld : RunEvent
{
    public required string ProjectPath { get; init; }

    /// <summary>"run" (a ticket's first run), "round" (send back, update with base), "review" (a review done again), "retro" or "evaluation".</summary>
    public required string Kind { get; init; }

    public string? TicketId { get; init; }

    /// <summary>One line for the owner: what waits.</summary>
    public required string Summary { get; init; }

    /// <summary>The galley command line that starts it, exactly as it would have been started.</summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary>What it may spend of the day's budget (0 when it takes whatever is left, see <see cref="OpenBudget"/>).</summary>
    public decimal PlannedUsd { get; init; }

    /// <summary>It has no budget of its own: it takes what is left of the day, so something must be left.</summary>
    public bool OpenBudget { get; init; }

    /// <summary>A round the owner sent back: the decision is recorded when the round really starts.</summary>
    public bool SendBack { get; init; }

    public string? Note { get; init; }

    /// <summary>Why it waits.</summary>
    public required string Reason { get; init; }

    /// <summary>"desktop", "assistant" (a request the owner approved), "plan" (a ticket of an approved plan) or "cli".</summary>
    public required string HeldBy { get; init; }
}

/// <summary>Held work left the queue: it was started, or the owner discarded it, or it was no longer possible.</summary>
public sealed record WorkReleased : RunEvent
{
    public required bool Started { get; init; }
    public required string ReleasedBy { get; init; }
    public string? Outcome { get; init; }
}
