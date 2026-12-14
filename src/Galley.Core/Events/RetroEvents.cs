using System.Text.Json.Serialization;

namespace Galley.Core.Events;

// Retro events use the retro's id (e.g. "retro-20261120-201500-ab12") as their RunId: a retro is
// recorded in the same append-only log as runs, but it is not a run and the runs view ignores it.

/// <summary>Where a failure's fix belongs (Markdock blueprint §8.2): one cause per failure.</summary>
public enum FailureCauseKind
{
    /// <summary>The code matches the ticket, not the intent: the ticket was unclear.</summary>
    SpecGap,

    /// <summary>The agent did not know a convention or a trap.</summary>
    MissingContext,

    /// <summary>The agent knew the goal but got the steps wrong.</summary>
    MissingProcedure,

    /// <summary>A defect passed the checks.</summary>
    MissingCheck,

    /// <summary>Tools, permissions, flaky tests.</summary>
    Environment,

    /// <summary>The task was too large or too vague for the model in the role.</summary>
    ModelLimit,
}

/// <summary>Where a proposed change lands.</summary>
public enum ProposalLayer
{
    /// <summary>The project's .galley/instructions.md (through a ticket and a pull request).</summary>
    Instructions,

    /// <summary>The project's settings in projects.json (applied on the owner's click).</summary>
    Settings,

    /// <summary>How the owner or Galley works: a note for the owner, nothing applied.</summary>
    Process,
}

/// <summary>A project setting a proposal changes, e.g. add "Bash(git log:*)" to allow.</summary>
public sealed record SettingChange
{
    /// <summary>allow, check, model, agent, review_model, review_agent, time_limit_minutes or budget_usd.</summary>
    public required string Key { get; init; }

    /// <summary>set, add or remove (add and remove only for allow).</summary>
    public required string Op { get; init; }

    public string Value { get; init; } = "";
}

/// <summary>One failure (a red check, a send back, a missed intent line, a refusal...) and its cause.</summary>
public sealed record FailureCause
{
    public required string RunId { get; init; }
    public string? TicketId { get; init; }
    public required FailureCauseKind Cause { get; init; }
    public string? Note { get; init; }
}

/// <summary>A change the retro proposes, with its evidence.</summary>
public sealed record RetroProposal
{
    /// <summary>"P1", "P2", "P3".</summary>
    public required string Id { get; init; }

    public required string Title { get; init; }
    public required ProposalLayer Layer { get; init; }
    public FailureCauseKind? Cause { get; init; }

    /// <summary>For instructions: the text to put in .galley/instructions.md; otherwise what to change and why.</summary>
    public required string Change { get; init; }

    public SettingChange? Setting { get; init; }

    /// <summary>Runs that show the problem (known runs only).</summary>
    public IReadOnlyList<string> Evidence { get; init; } = [];

    public string? ExpectedEffect { get; init; }

    /// <summary>Fewer than two runs back the proposal (the blueprint asks for at least two).</summary>
    [JsonIgnore]
    public bool WeakEvidence => Evidence.Count < 2;
}

/// <summary>A retro was started for a project.</summary>
public sealed record RetroStarted : RunEvent
{
    public required string ProjectPath { get; init; }
    public required string Agent { get; init; }
    public string? Model { get; init; }

    /// <summary>The runs it looks at.</summary>
    public IReadOnlyList<string> RunIds { get; init; } = [];

    public int? HostProcessId { get; init; }
}

/// <summary>The retro's result: causes of failures and at most three proposals.</summary>
public sealed record RetroFinished : RunEvent
{
    public required string ProjectPath { get; init; }
    public required string Agent { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<FailureCause> Causes { get; init; } = [];
    public IReadOnlyList<RetroProposal> Proposals { get; init; } = [];
    public string? Summary { get; init; }
    public decimal? CostUsd { get; init; }
    public long Tokens { get; init; }

    /// <summary>Set when the retro could not be done.</summary>
    public string? Error { get; init; }
}

/// <summary>The owner accepted or rejected a retro proposal, and what Galley did with it.</summary>
public sealed record RetroDecided : RunEvent
{
    public required string ProposalId { get; init; }
    public required bool Accepted { get; init; }
    public required string DecidedBy { get; init; }
    public string? Note { get; init; }

    /// <summary>What accepting did, e.g. "Created ticket R-001" or "allow += Bash(git log:*)".</summary>
    public string? Outcome { get; init; }

    /// <summary>The ticket created for an accepted instructions change.</summary>
    public string? TicketId { get; init; }

    /// <summary>
    /// For an accepted change of the project's agent or model: the change that takes it back (the value it had; an
    /// empty value means it was not set). Null for everything else: nothing to undo in one move.
    /// </summary>
    public SettingChange? Undo { get; init; }
}

/// <summary>An accepted settings change of a retro (RunId) was taken back: the setting has the value it had before.</summary>
public sealed record RetroUndone : RunEvent
{
    public required string ProposalId { get; init; }
    public required string UndoneBy { get; init; }
    public string? Outcome { get; init; }
}

/// <summary>
/// An instructions change (the branch of an R ticket) is tried on earlier tickets: each original run is
/// repeated from its starting commit with the new instructions. The events use the evaluation's id as RunId.
/// </summary>
public sealed record EvaluationStarted : RunEvent
{
    public required string ProjectPath { get; init; }

    /// <summary>The ticket that changes the instructions, e.g. R-001.</summary>
    public required string TicketId { get; init; }

    public required string InstructionsBranch { get; init; }
    public required string InstructionsVersion { get; init; }
    public IReadOnlyList<string> OriginalRunIds { get; init; } = [];
    public int Repeat { get; init; } = 1;
    public int? HostProcessId { get; init; }
}

public sealed record EvaluationFinished : RunEvent
{
    public string? Error { get; init; }
}
