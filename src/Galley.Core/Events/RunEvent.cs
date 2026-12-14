using System.Text.Json.Serialization;

namespace Galley.Core.Events;

/// <summary>
/// Something that happened during a run. Events are agent-independent: adapters translate
/// their native protocol into these types. Stored append-only; every view is derived from them.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(RunStarted), "run_started")]
[JsonDerivedType(typeof(WorktreeCreated), "worktree_created")]
[JsonDerivedType(typeof(AgentSessionStarted), "agent_session_started")]
[JsonDerivedType(typeof(AgentMessage), "agent_message")]
[JsonDerivedType(typeof(ToolCall), "tool_call")]
[JsonDerivedType(typeof(ToolResult), "tool_result")]
[JsonDerivedType(typeof(UsageReported), "usage")]
[JsonDerivedType(typeof(LimitsReported), "limits_reported")]
[JsonDerivedType(typeof(StopRequested), "stop_requested")]
[JsonDerivedType(typeof(ChangesCommitted), "changes_committed")]
[JsonDerivedType(typeof(BranchHeadRecorded), "branch_head")]
[JsonDerivedType(typeof(WorkspaceRemoved), "workspace_removed")]
[JsonDerivedType(typeof(BaseBranchMerged), "base_branch_merged")]
[JsonDerivedType(typeof(BranchPushed), "branch_pushed")]
[JsonDerivedType(typeof(PullRequestOpened), "pull_request_opened")]
[JsonDerivedType(typeof(CheckFinished), "check_finished")]
[JsonDerivedType(typeof(SetupFinished), "setup_finished")]
[JsonDerivedType(typeof(ReviewFinished), "review_finished")]
[JsonDerivedType(typeof(TicketDecided), "ticket_decided")]
[JsonDerivedType(typeof(RetroStarted), "retro_started")]
[JsonDerivedType(typeof(RetroFinished), "retro_finished")]
[JsonDerivedType(typeof(RetroDecided), "retro_decided")]
[JsonDerivedType(typeof(RetroUndone), "retro_undone")]
[JsonDerivedType(typeof(EvaluationStarted), "evaluation_started")]
[JsonDerivedType(typeof(EvaluationFinished), "evaluation_finished")]
[JsonDerivedType(typeof(AssistantMessage), "assistant_message")]
[JsonDerivedType(typeof(AssistantRequested), "assistant_requested")]
[JsonDerivedType(typeof(AssistantRequestDecided), "assistant_request_decided")]
[JsonDerivedType(typeof(WorkPlanProposed), "plan_proposed")]
[JsonDerivedType(typeof(WorkPlanDecided), "plan_decided")]
[JsonDerivedType(typeof(WorkPlanStarted), "plan_started")]
[JsonDerivedType(typeof(WorkPlanCommandsSet), "plan_commands_set")]
[JsonDerivedType(typeof(GoalSet), "goal_set")]
[JsonDerivedType(typeof(GoalEnded), "goal_ended")]
[JsonDerivedType(typeof(GoalClaimed), "goal_claimed")]
[JsonDerivedType(typeof(GoalClaimRefused), "goal_claim_refused")]
[JsonDerivedType(typeof(WorkPlanCancelled), "plan_cancelled")]
[JsonDerivedType(typeof(WorkHeld), "work_held")]
[JsonDerivedType(typeof(WorkReleased), "work_released")]
[JsonDerivedType(typeof(ActionFailed), "action_failed")]
[JsonDerivedType(typeof(FindingDecided), "finding_decided")]
[JsonDerivedType(typeof(RunFinished), "run_finished")]
public abstract record RunEvent
{
    public Guid EventId { get; init; } = Guid.NewGuid();
    public required string RunId { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// An event in the log that this version of Galley cannot read: written by a newer version (the app and the
/// command line can be of different versions and share one log), or damaged. It is never written; readers get
/// it in place of the event so that one such row does not stop everything, and views skip it.
/// </summary>
public sealed record UnknownEvent : RunEvent
{
    /// <summary>The event's "type" as stored, or "unreadable".</summary>
    public required string Type { get; init; }
}

/// <summary>Galley started a run of an agent on a ticket.</summary>
public sealed record RunStarted : RunEvent
{
    public required string TicketId { get; init; }
    public required string TicketTitle { get; init; }
    public required string Agent { get; init; }
    public string? Model { get; init; }

    /// <summary>The project directory the run was started for (the worktree is created from it).</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Process of the Galley host running this run; lets views spot runs whose host died.</summary>
    public int? HostProcessId { get; init; }

    /// <summary>1 for a ticket's first run; 2, 3… when the owner sent the work back.</summary>
    public int Round { get; init; } = 1;

    /// <summary>The run this one continues on the same branch (send back), if any.</summary>
    public string? ContinuesRunId { get; init; }

    /// <summary>What the run may spend in USD (author and reviewer together); null when neither reports cost.</summary>
    public decimal? BudgetUsd { get; init; }

    /// <summary>
    /// Set when the run only tests a change of the project's instructions on an earlier ticket: it is
    /// compared with the original run and never becomes part of the ticket's plan or pull request.
    /// </summary>
    public string? EvaluationId { get; init; }

    /// <summary>The agent profile the run was started with (its name then), if any.</summary>
    public string? Profile { get; init; }
}

/// <summary>The run got its own git worktree on its own branch.</summary>
public sealed record WorktreeCreated : RunEvent
{
    public required string RepositoryRoot { get; init; }
    public required string Path { get; init; }
    public required string Branch { get; init; }
    public required string BaseRef { get; init; }
    public required string BaseCommit { get; init; }

    /// <summary>The branch the run started from, e.g. "main" (null when started from a detached commit).</summary>
    public string? BaseBranch { get; init; }

    /// <summary>True when a later round reuses the worktree of an earlier run.</summary>
    public bool Reused { get; init; }

    /// <summary>Version (content hash) of the project's .galley/instructions.md the agent got; null = none.</summary>
    public string? InstructionsVersion { get; init; }

    /// <summary>The skills the agent got (its profile's), as they were then.</summary>
    public IReadOnlyList<SkillGiven> Skills { get; init; } = [];
}

/// <summary>A skill an agent got, with its version (a hash of its files).</summary>
public sealed record SkillGiven(string Name, string Version);

/// <summary>The agent process is up and reported its session details.</summary>
public sealed record AgentSessionStarted : RunEvent
{
    public required string SessionId { get; init; }
    public string? AgentVersion { get; init; }
    public string? Model { get; init; }
}

/// <summary>Text the agent wrote for the human.</summary>
public sealed record AgentMessage : RunEvent
{
    public required string Text { get; init; }
}

/// <summary>The agent invoked a tool (read a file, edited, ran a command...).</summary>
public sealed record ToolCall : RunEvent
{
    public required string ToolCallId { get; init; }
    public required string ToolName { get; init; }
    public required string InputJson { get; init; }
}

/// <summary>The outcome of a tool call.</summary>
public sealed record ToolResult : RunEvent
{
    public required string ToolCallId { get; init; }
    public bool IsError { get; init; }
    public required string Output { get; init; }
}

/// <summary>Token usage and cost as reported by the agent.</summary>
public sealed record UsageReported : RunEvent
{
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public decimal? CostUsd { get; init; }
    public int Turns { get; init; }
    public long DurationMs { get; init; }
}

/// <summary>One usage window of an agent's subscription, e.g. the 5-hour or 7-day limit.</summary>
public sealed record LimitWindow
{
    public required string Name { get; init; }

    /// <summary>Share of the window already used, 0 to 1.</summary>
    public double Utilization { get; init; }

    public DateTimeOffset? ResetsAt { get; init; }
    public string? Status { get; init; }
}

/// <summary>The agent reported how much of its usage limits is used.</summary>
public sealed record LimitsReported : RunEvent
{
    public required string Agent { get; init; }
    public IReadOnlyList<LimitWindow> Windows { get; init; } = [];
}

/// <summary>
/// Someone asked for the run to stop (e.g. from the desktop app). The process running it watches
/// the log for this event and stops the agent gently: changes are committed, the run ends as stopped.
/// </summary>
public sealed record StopRequested : RunEvent
{
    public required string RequestedBy { get; init; }
}

/// <summary>The owner cleaned up: the run's worktree was removed (and its branch, when merged or an evaluation).</summary>
public sealed record WorkspaceRemoved : RunEvent
{
    public required string Path { get; init; }
    public required string Branch { get; init; }
    public bool BranchDeleted { get; init; }
    public required string RemovedBy { get; init; }
}

/// <summary>The run's changes were committed on its branch.</summary>
public sealed record ChangesCommitted : RunEvent
{
    public required string Branch { get; init; }
    public required string Commit { get; init; }
    public int FilesChanged { get; init; }
    public int Insertions { get; init; }
    public int Deletions { get; init; }
}

/// <summary>
/// Where the run's branch stood when the run ended, for a run in which Galley committed nothing (the agent
/// changed nothing, or git made the commit itself: a clean merge of the base). It is what the check and the
/// review looked at, so it is what a merge must be held to.
/// </summary>
public sealed record BranchHeadRecorded : RunEvent
{
    public required string Branch { get; init; }
    public required string Commit { get; init; }
}

/// <summary>The latest base branch was merged into the run's branch before the agent started (send back after a conflict).</summary>
public sealed record BaseBranchMerged : RunEvent
{
    public required string BaseBranch { get; init; }

    /// <summary>Files left with conflict markers for the agent to resolve.</summary>
    public IReadOnlyList<string> Conflicts { get; init; } = [];
}

/// <summary>The run's branch was pushed to the remote.</summary>
public sealed record BranchPushed : RunEvent
{
    public required string Branch { get; init; }
    public required string Commit { get; init; }
}

/// <summary>A pull request was opened for the run's branch.</summary>
public sealed record PullRequestOpened : RunEvent
{
    public required int Number { get; init; }
    public required string Url { get; init; }
    public required string Branch { get; init; }
    public required string BaseBranch { get; init; }
}

/// <summary>The project's check command (e.g. its tests) ran in the run's worktree after the agent finished.</summary>
/// <summary>
/// The project's setup (e.g. "npm ci"), run by Galley in a new worktree before the agent starts, so the agent finds
/// the project buildable. A failed setup ends the run before the agent costs anything.
/// </summary>
public sealed record SetupFinished : RunEvent
{
    public required string Command { get; init; }
    public required bool Passed { get; init; }
    public int? ExitCode { get; init; }
    public bool TimedOut { get; init; }
    public long DurationMs { get; init; }

    /// <summary>The last lines of the command's output.</summary>
    public string Output { get; init; } = "";
}

public sealed record CheckFinished : RunEvent
{
    public required string Command { get; init; }
    public required bool Passed { get; init; }

    /// <summary>Null when the command could not start or was cut off.</summary>
    public int? ExitCode { get; init; }

    public bool TimedOut { get; init; }
    public long DurationMs { get; init; }

    /// <summary>The last lines of the command's output (stdout and stderr together).</summary>
    public string Output { get; init; } = "";
}

public enum IntentStatus
{
    Met,
    Partly,
    Missed,
}

/// <summary>The reviewer's judgement of one Intent line.</summary>
public sealed record IntentVerdict
{
    public required string Line { get; init; }
    public required IntentStatus Status { get; init; }
    public string? Reason { get; init; }
}

/// <summary>
/// A second agent, on a different model and with read-only tools, compared the run's changes with
/// the ticket's Intent.
/// </summary>
public sealed record ReviewFinished : RunEvent
{
    public required string Agent { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<IntentVerdict> Intent { get; init; } = [];

    /// <summary>
    /// Problems the reviewer found beyond the Intent lines that must be fixed before a merge (wrong behaviour,
    /// lost data, breaches of the project's instructions). Reviews recorded before notes existed have everything here.
    /// </summary>
    public IReadOnlyList<string> Findings { get; init; } = [];

    /// <summary>
    /// Remarks that do not block a merge and do not send the work back: style, small cleanups, edge cases the
    /// reviewer could not verify, ideas for later.
    /// </summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public string? Summary { get; init; }
    public decimal? CostUsd { get; init; }

    /// <summary>Set when the review could not be done; the other fields are then empty.</summary>
    public string? Error { get; init; }
}

public enum TicketDecision
{
    Merged,
    SentBack,
    Dropped,
}

/// <summary>The owner (or GitHub, when a PR was merged or closed there) decided about a ticket's result.</summary>
public sealed record TicketDecided : RunEvent
{
    public required string TicketId { get; init; }
    public required TicketDecision Decision { get; init; }
    public string? Note { get; init; }

    /// <summary>"desktop", "cli" or "github".</summary>
    public required string DecidedBy { get; init; }

    public int? PullRequestNumber { get; init; }
    public string? MergeCommit { get; init; }
}

public enum RunOutcome
{
    Completed,
    Failed,
    Stopped,
}

/// <summary>The run ended.</summary>
public sealed record RunFinished : RunEvent
{
    public required RunOutcome Outcome { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }

    /// <summary>
    /// Set when the run did not fail but ran into a limit the owner set (see <see cref="PauseReasons"/>): its work
    /// is committed and it can be resumed where it stopped, on the owner's click. The outcome is then Stopped.
    /// </summary>
    public string? Paused { get; init; }
}

/// <summary>Which limit paused a run.</summary>
public static class PauseReasons
{
    /// <summary>From an adapter: the agent used up the budget it was given. Galley then says whose budget it was.</summary>
    public const string Budget = "budget";

    public const string DailyBudget = "daily_budget";
    public const string RunBudget = "run_budget";
    public const string TimeLimit = "time_limit";
}
