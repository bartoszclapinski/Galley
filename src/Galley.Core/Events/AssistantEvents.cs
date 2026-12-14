namespace Galley.Core.Events;

// Assistant events use the conversation's id (e.g. "chat-20261121-101500-ab12") as their RunId.

/// <summary>One message in a conversation with the Assistant.</summary>
public sealed record AssistantMessage : RunEvent
{
    /// <summary>"owner", "assistant", or "galley" for a message Galley wrote itself to wake the Assistant.</summary>
    public required string Role { get; init; }

    /// <summary>A wake: the runs it is about. Galley does not wake the Assistant for the same run twice.</summary>
    public IReadOnlyList<string> WokenFor { get; init; } = [];

    /// <summary>The Assistant could not be started for a wake: these runs count as not woken for again.</summary>
    public IReadOnlyList<string> WakeFailedFor { get; init; } = [];

    public required string Text { get; init; }

    /// <summary>The agent's session, so the next message continues the same conversation.</summary>
    public string? SessionId { get; init; }

    public string? Agent { get; init; }
    public string? Model { get; init; }
    /// <summary>
    /// As the agent reported it: for Claude Code the cost of the whole session up to this answer. What this answer
    /// alone cost is worked out by <see cref="Galley.Core.Assistant.AssistantProjection"/>, which is what everything reads.
    /// </summary>
    public decimal? CostUsd { get; init; }
    public long Tokens { get; init; }

    /// <summary>Set when the Assistant could not answer.</summary>
    public string? Error { get; init; }
}

/// <summary>Things the Assistant may ask Galley to do; each waits for the owner's confirmation, unless he delegated that kind of action.</summary>
public enum AssistantAction
{
    DraftTicket,
    StartRun,
    StopRun,
    SendBack,
    OpenPullRequest,
    StartRetro,

    /// <summary>Save a map of the project for its agents (<c>.galley/map.md</c>); the text is in Body.</summary>
    SaveProjectMap,

    /// <summary>Merge the ticket's pull request. Carried out only when <see cref="Galley.Core.Review.MergeGate"/> lets it through.</summary>
    Merge,

    /// <summary>
    /// Set the project's setup and/or check command (<see cref="AssistantRequested.Setup"/>, <see cref="AssistantRequested.Check"/>).
    /// Galley runs them on the owner's machine in every new worktree, so this is never delegated.
    /// </summary>
    SetProjectCommands,

    /// <summary>
    /// Set the project's goal (<see cref="AssistantRequested.Body"/>, <see cref="AssistantRequested.BudgetUsd"/>): from
    /// then on the manager's plans for it are approved without the owner, within that budget. Never delegated.
    /// </summary>
    SetGoal,
}

/// <summary>
/// The Assistant asked for an action. Nothing happens until the owner approves it in the app, or the app
/// carries it out itself because he delegated that kind of action (DecidedBy = "delegated"). Dropping,
/// permissions, budgets and instructions are not actions the Assistant can ask for at all.
/// </summary>
public sealed record AssistantRequested : RunEvent
{
    public required string RequestId { get; init; }
    public required AssistantAction Action { get; init; }

    /// <summary>The project's path.</summary>
    public string? Project { get; init; }

    public string? TicketId { get; init; }

    /// <summary>The run to stop.</summary>
    public string? TargetRunId { get; init; }

    public string? Agent { get; init; }
    public string? Model { get; init; }

    /// <summary>Start run: the agent profile, if any.</summary>
    public string? Profile { get; init; }

    /// <summary>Send back: the note for the agent.</summary>
    public string? Note { get; init; }

    /// <summary>Draft ticket: its title, intent lines and description.</summary>
    public string? Title { get; init; }

    public IReadOnlyList<string> Intent { get; init; } = [];
    public string? Body { get; init; }

    /// <summary>Set project commands: the new setup and check; null leaves that one as it is.</summary>
    public string? Setup { get; init; }

    public string? Check { get; init; }

    /// <summary>For <see cref="AssistantAction.SetGoal"/>: what all the work towards the goal may cost.</summary>
    public decimal? BudgetUsd { get; init; }

    /// <summary>One line for the owner: what will happen.</summary>
    public required string Summary { get; init; }
}

/// <summary>The owner approved or rejected an Assistant request, and what Galley did.</summary>
public sealed record AssistantRequestDecided : RunEvent
{
    public required string RequestId { get; init; }
    public required bool Approved { get; init; }
    public required string DecidedBy { get; init; }
    public string? Outcome { get; init; }
}
