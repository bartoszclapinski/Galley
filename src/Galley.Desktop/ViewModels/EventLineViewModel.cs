using System.Globalization;
using Galley.Core.Events;

namespace Galley.Desktop.ViewModels;

public enum LineKind
{
    Info,
    Tool,
    Error,
    Message,
    Summary,
}

/// <summary>One line in the log of a run.</summary>
public sealed record EventLineViewModel(string Time, LineKind Kind, string Marker, string Text)
{
    public bool IsTool => Kind == LineKind.Tool;
    public bool IsError => Kind == LineKind.Error;
    public bool IsMessage => Kind == LineKind.Message;
    public bool IsSummary => Kind == LineKind.Summary;

    /// <summary>When it happened (for how long a step took).</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>For a tool call: the tool and what it was called with, as data (the text is only for showing).</summary>
    public string? ToolName { get; init; }

    public string? ToolDetail { get; init; }

    /// <summary>The line for an event, or null for events not worth a line (e.g. successful tool results).</summary>
    public static EventLineViewModel? From(RunEvent e)
    {
        var time = e.OccurredAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        EventLineViewModel? line = e switch
        {
            RunStarted s => new(time, LineKind.Info, "▶", $"Run started: {s.TicketId} {s.TicketTitle}{(s.Round > 1 ? $" (round {s.Round})" : "")}"),
            WorktreeCreated { Reused: true } w => new(time, LineKind.Info, "⑂", $"Continuing in the worktree of branch {w.Branch}"),
            WorktreeCreated w => new(time, LineKind.Info, "⑂", $"Worktree on branch {w.Branch} (from {w.BaseBranch ?? w.BaseRef} {Short(w.BaseCommit)})"),
            ChangesCommitted c => new(time, LineKind.Summary, "✓", $"Committed {Short(c.Commit)} on {c.Branch}: {c.FilesChanged} files, +{c.Insertions} −{c.Deletions}"),
            BaseBranchMerged m => m.Conflicts.Count == 0
                ? new(time, LineKind.Info, "⑂", $"Merged latest {m.BaseBranch} into the branch, no conflicts")
                : new(time, LineKind.Error, "⑂", $"Merged latest {m.BaseBranch}; conflicts for the agent to resolve: {string.Join(", ", m.Conflicts)}"),
            BranchPushed p => new(time, LineKind.Info, "↑", $"Pushed {Short(p.Commit)} to origin/{p.Branch}"),
            PullRequestOpened pr => new(time, LineKind.Summary, "⇄", $"Pull request #{pr.Number} opened against {pr.BaseBranch}: {pr.Url}"),
            TicketDecided d => new(time, d.Decision == TicketDecision.Dropped ? LineKind.Error : LineKind.Summary, "◆",
                $"{d.Decision switch { TicketDecision.Merged => "Merged", TicketDecision.SentBack => "Sent back", _ => "Dropped" }} by {d.DecidedBy}{(string.IsNullOrWhiteSpace(d.Note) ? "" : $": {d.Note}")}"),
            SetupFinished { Passed: true } s => new(time, LineKind.Summary, "✓", $"Setup done: {s.Command} ({s.DurationMs / 1000.0:0} s)"),
            SetupFinished s => new(time, LineKind.Error, "✗",
                $"Setup failed: {s.Command}{(s.TimedOut ? " (timed out)" : s.ExitCode is { } setupCode ? $" (exit {setupCode})" : "")}\n{string.Join("\n", s.Output.Split('\n').TakeLast(15))}"),
            CheckFinished { Passed: true } c => new(time, LineKind.Summary, "✓", $"Check passed: {c.Command}"),
            CheckFinished c => new(time, LineKind.Error, "✗",
                $"Check failed: {c.Command}{(c.TimedOut ? " (timed out)" : c.ExitCode is { } code ? $" (exit {code})" : "")}"),
            ReviewFinished { Error: { } error } r => new(time, LineKind.Error, "◇", $"No review ({r.Model ?? r.Agent}): {error}"),
            ReviewFinished r => new(time, LineKind.Summary, "◇",
                $"Reviewed by {r.Model ?? r.Agent}: {r.Intent.Count(v => v.Status == IntentStatus.Met)}/{r.Intent.Count} intent lines met, {r.Findings.Count} finding{(r.Findings.Count == 1 ? "" : "s")}{(r.Notes.Count > 0 ? $", {r.Notes.Count} note{(r.Notes.Count == 1 ? "" : "s")}" : "")}"),
            AgentSessionStarted s => new(time, LineKind.Info, "·", $"Session {s.SessionId} · Claude Code {s.AgentVersion} · {s.Model}"),
            ToolCall c => new(time, LineKind.Tool, "›", $"{c.ToolName}  {ToolInput.Describe(c.InputJson)}") { ToolName = c.ToolName, ToolDetail = ToolInput.Describe(c.InputJson) },
            ToolResult { IsError: true } r => new(time, LineKind.Error, "!", ToolInput.FirstLine(r.Output)),
            AgentMessage m => new(time, LineKind.Message, "”", m.Text.Trim()),
            UsageReported u => new(time, LineKind.Info, "Σ", Usage(u)),
            RunFinished f => new(time, f.Outcome == RunOutcome.Completed ? LineKind.Summary : LineKind.Error, "■",
                f.Outcome switch
                {
                    RunOutcome.Completed => "Completed",
                    RunOutcome.Stopped => f.Paused is null ? "Stopped" : f.Error ?? "Paused",
                    _ => $"Failed{(f.Error is null ? "" : $": {f.Error}")}",
                }),
            _ => null,
        };
        return line is null ? null : line with { At = e.OccurredAt };
    }

    private static string Short(string commit) => commit[..Math.Min(8, commit.Length)];

    private static string Usage(UsageReported u)
    {
        var cost = u.CostUsd is { } c ? "$" + c.ToString("0.0000", CultureInfo.InvariantCulture) : "cost unknown";
        var seconds = (u.DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        return $"{seconds} s · {u.Turns} turns · {u.InputTokens + u.OutputTokens:N0} tokens (+{u.CacheReadTokens + u.CacheWriteTokens:N0} cache) · {cost}";
    }
}
