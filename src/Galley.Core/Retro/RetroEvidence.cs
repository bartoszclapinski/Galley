using System.Globalization;
using System.Text;
using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Retro;

/// <summary>
/// What happened in a project's runs, written out from the event log for the retro agent. Galley builds
/// it, not a model: the facts (rounds, the owner's notes, checks, the reviewer's verdicts, decisions,
/// refused tools, failures, cost) are exact; the agent only interprets them.
/// </summary>
public static class RetroEvidence
{
    /// <summary>Finished runs that started after the last retro (all of them when there was none).</summary>
    public static IReadOnlyList<RunSummary> RunsSince(IEnumerable<RunSummary> projectRuns, DateTimeOffset? lastRetro) =>
        projectRuns
            .Where(r => r.Status != RunStatus.Running && (lastRetro is null || r.StartedAt > lastRetro))
            .OrderBy(r => r.StartedAt)
            .ToList();

    /// <param name="runs">The runs to describe.</param>
    /// <param name="intentByTicket">The tickets' Intent lines, when the ticket files are still there.</param>
    public static string Build(IReadOnlyList<RunSummary> runs, IReadOnlyDictionary<string, IReadOnlyList<string>> intentByTicket)
    {
        var text = new StringBuilder();
        AppendProfiles(text, runs);
        foreach (var ticket in runs.GroupBy(r => r.TicketId))
        {
            var first = ticket.First();
            text.AppendLine($"## Ticket {ticket.Key}: {first.TicketTitle}");
            if (intentByTicket.TryGetValue(ticket.Key, out var intent) && intent.Count > 0)
            {
                text.AppendLine("Intent:");
                foreach (var line in intent)
                {
                    text.AppendLine($"- {line}");
                }
            }

            foreach (var run in ticket)
            {
                text.AppendLine().AppendLine(Describe(run));
            }

            text.AppendLine();
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// The runs side by side per agent profile, when they did not all have the same one: which way of working fails
    /// where another does not is the first thing a retro should see, before the tickets one by one.
    /// </summary>
    private static void AppendProfiles(StringBuilder text, IReadOnlyList<RunSummary> runs)
    {
        var groups = runs.GroupBy(r => r.Profile ?? "(no profile)").OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        if (groups.Count < 2)
        {
            return;
        }

        text.AppendLine("## By agent profile");
        foreach (var group in groups)
        {
            var list = group.ToList();
            var costs = list.Where(r => r.CostUsd is not null).Select(r => r.CostUsd!.Value).ToList();
            text.AppendLine(
                $"- {group.Key}: {list.Count} runs on {list.Select(r => r.TicketId).Distinct().Count()} tickets; {list.Count(r => r.Status == RunStatus.Failed)} failed, "
                + $"{list.Count(r => r.Check is { Passed: false })} with a failed check, {list.Count(r => r.Round > 1)} were a later round, "
                + $"{list.Count(r => r.Decision is { Decision: TicketDecision.SentBack })} sent back, {list.Sum(r => r.ToolRefusals)} tool calls refused"
                + (costs.Count > 0 ? FormattableString.Invariant($"; ${costs.Sum():0.00} in all, ${costs.Average():0.00} a run") : ""));
        }

        text.AppendLine();
    }

    private static string Describe(RunSummary run)
    {
        var text = new StringBuilder()
            .AppendLine($"### Run {run.RunId} (round {run.Round})")
            .AppendLine($"- Agent: {run.Agent}{(run.Model is null ? "" : $" ({run.Model})")}; profile: {run.Profile ?? "none"}; instructions version: {run.InstructionsVersion ?? "none"}")
            .AppendLine($"- Outcome: {run.Status.ToString().ToLowerInvariant()}{(run.Error is null ? "" : $" — {run.Error}")}")
            .AppendLine($"- Effort: {Duration(run)}, {run.Turns} turns, {run.ToolCalls} tool calls, {Cost(run)}")
            .AppendLine($"- Changes: {(run.Commit is null ? "none committed" : $"{run.FilesChanged} files, +{run.Insertions} -{run.Deletions}")}");

        if (run.BaseMergeConflicts.Count > 0)
        {
            text.AppendLine($"- Merge conflicts with the base branch: {string.Join(", ", run.BaseMergeConflicts)}");
        }

        if (run.ToolErrorCount > 0)
        {
            text.AppendLine($"- Failed tool calls: {run.ToolErrorCount} ({run.ToolRefusals} refused for lack of permission), e.g.: {string.Join(" | ", run.ToolErrors)}");
        }

        if (run.Check is { } check)
        {
            text.AppendLine($"- Check `{check.Command}`: {(check.Passed ? "passed" : "FAILED")}");
            if (!check.Passed && check.Output.Length > 0)
            {
                text.AppendLine("  Last output lines: " + string.Join(" / ", check.Output.Split('\n').TakeLast(8).Select(l => l.Trim())));
            }
        }

        switch (run.Review)
        {
            case { Error: { } error }:
                text.AppendLine($"- Reviewer: no review ({error})");
                break;
            case { } review:
                text.AppendLine($"- Reviewer ({review.Model ?? review.Agent}): {review.Intent.Count(v => v.Status == IntentStatus.Met)}/{review.Intent.Count} intent lines met");
                foreach (var verdict in review.Intent.Where(v => v.Status != IntentStatus.Met))
                {
                    text.AppendLine($"  - {verdict.Status.ToString().ToLowerInvariant()}: {verdict.Line} — {verdict.Reason}");
                }

                foreach (var finding in review.Findings)
                {
                    text.AppendLine($"  - finding: {finding}");
                }

                break;
        }

        if (run.Decision is { } decision)
        {
            var what = decision.Decision switch
            {
                TicketDecision.Merged => "MERGED",
                TicketDecision.SentBack => "SENT BACK for another round",
                _ => "DROPPED",
            };
            text.AppendLine($"- Owner's decision: {what} (by {decision.DecidedBy}){(string.IsNullOrWhiteSpace(decision.Note) ? "" : $"; note: \"{decision.Note.Trim()}\"")}");
        }

        if (!string.IsNullOrWhiteSpace(run.Summary))
        {
            var summary = run.Summary.Trim().Replace("\r\n", "\n");
            text.AppendLine("- Agent's report (start): " + (summary.Length <= 600 ? summary : summary[..600] + " [...]").Replace("\n", " "));
        }

        return text.ToString().TrimEnd();
    }

    private static string Duration(RunSummary run) =>
        run.FinishedAt is { } end ? $"{(end - run.StartedAt).TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture)} min" : "unknown time";

    private static string Cost(RunSummary run) =>
        run.CostUsd is { } c ? "$" + c.ToString("0.000", CultureInfo.InvariantCulture)
        : run.Tokens > 0 ? $"{run.Tokens} tokens (no cost reported)"
        : "cost unknown";
}
