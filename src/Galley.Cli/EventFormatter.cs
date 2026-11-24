using System.Globalization;
using Galley.Core.Events;

namespace Galley.Cli;

/// <summary>Turns run events into short, readable terminal lines.</summary>
public static class EventFormatter
{
    public static string Format(RunEvent e) => e switch
    {
        RunStarted s => $"run {s.RunId}\n  ticket {s.TicketId}: {s.TicketTitle}\n  agent  {s.Agent}{(s.Model is null ? "" : $" ({s.Model})")} in {s.WorkingDirectory}",
        WorktreeCreated w => $"  branch {w.Branch} (from {w.BaseRef} {Short(w.BaseCommit)})\n  worktree {w.Path}",
        ChangesCommitted c => $"  committed {Short(c.Commit)} on {c.Branch}: {c.FilesChanged} files, +{c.Insertions} -{c.Deletions}",
        BaseBranchMerged m => m.Conflicts.Count == 0
            ? $"  merged origin/{m.BaseBranch} into the branch (no conflicts)"
            : $"  merged origin/{m.BaseBranch}: conflicts in {string.Join(", ", m.Conflicts)}",
        BranchPushed p => $"  pushed {Short(p.Commit)} to origin/{p.Branch}",
        PullRequestOpened pr => $"  pull request #{pr.Number}: {pr.Url}",
        TicketDecided d => $"  decision: {d.Decision.ToString().ToLowerInvariant()} by {d.DecidedBy}{(d.Note is null ? "" : $" ({d.Note})")}",
        CheckFinished c => c.Passed
            ? $"  check passed: {c.Command} ({Seconds(c.DurationMs)})"
            : $"  check FAILED: {c.Command} ({(c.TimedOut ? "timed out" : $"exit {c.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"}")})\n{Indent(Tail(c.Output, 15))}",
        ReviewFinished { Error: { } error } r => $"  review ({r.Model ?? r.Agent}): not done: {error}",
        ReviewFinished r => FormatReview(r),
        AgentSessionStarted s => $"  session {s.SessionId} | Claude Code {s.AgentVersion} | {s.Model}",
        ToolCall c => $"  > {c.ToolName} {ToolInput.Describe(c.InputJson)}",
        ToolResult { IsError: true } r => $"    ! {ToolInput.FirstLine(r.Output)}",
        ToolResult => "",
        AgentMessage m => Indent(m.Text),
        UsageReported u => $"  {Seconds(u.DurationMs)} | {u.Turns} turns | tokens in {Compact(u.InputTokens)} out {Compact(u.OutputTokens)} cache {Compact(u.CacheReadTokens + u.CacheWriteTokens)} | {Cost(u.CostUsd)}",
        RunFinished { Outcome: RunOutcome.Completed } => "done: completed",
        RunFinished { Outcome: RunOutcome.Stopped, Paused: not null } f => $"done: paused ({f.Error})",
        RunFinished { Outcome: RunOutcome.Stopped } => "done: stopped",
        RunFinished f => $"done: FAILED{(f.Error is null ? "" : $" ({f.Error})")}",
        _ => "",
    };

    private static string FormatReview(ReviewFinished r)
    {
        var lines = new List<string> { $"  review ({r.Model ?? r.Agent}, {Cost(r.CostUsd)}): {r.Intent.Count(v => v.Status == IntentStatus.Met)}/{r.Intent.Count} intent lines met" };
        lines.AddRange(r.Intent.Select(v => $"    [{v.Status.ToString().ToLowerInvariant()}] {v.Line}{(v.Status == IntentStatus.Met || v.Reason is null ? "" : $" ({v.Reason})")}"));
        lines.AddRange(r.Findings.Select(f => $"    finding: {f}"));
        lines.AddRange(r.Notes.Select(n => $"    note: {n}"));
        return string.Join("\n", lines);
    }

    private static string Tail(string text, int count) => string.Join("\n", text.Split('\n').TakeLast(count));

    private static string Short(string commit) => commit[..Math.Min(8, commit.Length)];

    private static string Indent(string text) =>
        string.Join("\n", text.Split('\n').Select(line => "  | " + line.TrimEnd('\r')));

    private static string Seconds(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    private static string Compact(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (n / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    private static string Cost(decimal? usd) =>
        usd is { } value ? "$" + value.ToString("0.0000", CultureInfo.InvariantCulture) : "cost unknown";
}
