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

    /// <summary>The line for an event, or null for events not worth a line (e.g. successful tool results).</summary>
    public static EventLineViewModel? From(RunEvent e)
    {
        var time = e.OccurredAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return e switch
        {
            RunStarted s => new(time, LineKind.Info, "▶", $"Run started: {s.TicketId} {s.TicketTitle}"),
            WorktreeCreated w => new(time, LineKind.Info, "⑂", $"Worktree on branch {w.Branch} (from {w.BaseRef} {Short(w.BaseCommit)})"),
            ChangesCommitted c => new(time, LineKind.Summary, "✓", $"Committed {Short(c.Commit)} on {c.Branch}: {c.FilesChanged} files, +{c.Insertions} −{c.Deletions}"),
            AgentSessionStarted s => new(time, LineKind.Info, "·", $"Session {s.SessionId} · Claude Code {s.AgentVersion} · {s.Model}"),
            ToolCall c => new(time, LineKind.Tool, "›", $"{c.ToolName}  {ToolInput.Describe(c.InputJson)}"),
            ToolResult { IsError: true } r => new(time, LineKind.Error, "!", ToolInput.FirstLine(r.Output)),
            AgentMessage m => new(time, LineKind.Message, "”", m.Text.Trim()),
            UsageReported u => new(time, LineKind.Info, "Σ", Usage(u)),
            RunFinished f => new(time, f.Outcome == RunOutcome.Completed ? LineKind.Summary : LineKind.Error, "■",
                f.Outcome switch
                {
                    RunOutcome.Completed => "Completed",
                    RunOutcome.Stopped => "Stopped",
                    _ => $"Failed{(f.Error is null ? "" : $": {f.Error}")}",
                }),
            _ => null,
        };
    }

    private static string Short(string commit) => commit[..Math.Min(8, commit.Length)];

    private static string Usage(UsageReported u)
    {
        var cost = u.CostUsd is { } c ? "$" + c.ToString("0.0000", CultureInfo.InvariantCulture) : "cost unknown";
        var seconds = (u.DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        return $"{seconds} s · {u.Turns} turns · {u.InputTokens + u.OutputTokens:N0} tokens (+{u.CacheReadTokens + u.CacheWriteTokens:N0} cache) · {cost}";
    }
}
