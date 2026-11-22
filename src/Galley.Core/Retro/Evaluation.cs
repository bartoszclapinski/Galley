using System.Globalization;
using System.Text.RegularExpressions;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Retro;

/// <summary>What one run achieved, for comparing an original run with its evaluation runs.</summary>
public sealed record RunMetrics(
    string RunId,
    RunStatus Status,
    bool? CheckPassed,
    int IntentMet,
    int IntentTotal,
    int Findings,
    int Refusals,
    int ToolErrors,
    decimal? CostUsd,
    long Tokens,
    TimeSpan? Duration,
    string? AgentVersion = null)
{
    public static RunMetrics Of(RunSummary run) => new(
        run.RunId,
        run.Status,
        run.Check?.Passed,
        run.Review is { Error: null } r ? r.Intent.Count(v => v.Status == IntentStatus.Met) : 0,
        run.Review is { Error: null } t ? t.Intent.Count : 0,
        run.Review is { Error: null } f ? f.Findings.Count : 0,
        run.ToolRefusals,
        run.ToolErrorCount,
        run.CostUsd,
        run.Tokens,
        run.FinishedAt - run.StartedAt,
        run.AgentVersion);

    /// <summary>Finished and not failing its check.</summary>
    public bool Passed => Status == RunStatus.Completed && CheckPassed != false;
}

public enum EvaluationVerdict
{
    /// <summary>Not every evaluation run has finished.</summary>
    Pending,
    Better,
    NoClearChange,
    Worse,
}

/// <summary>One earlier ticket: its original run and the runs repeated with the new instructions.</summary>
public sealed record EvaluationRow(string TicketId, RunMetrics Original, IReadOnlyList<RunMetrics> Evaluated);

public sealed record EvaluationReport(IReadOnlyList<EvaluationRow> Rows, EvaluationVerdict Verdict, string Reason);

/// <summary>An evaluation as derived from its events and its runs.</summary>
public sealed record EvaluationSummary(EvaluationStarted Started, EvaluationFinished? Finished)
{
    public string Id => Started.RunId;
}

/// <summary>
/// Tries an accepted instructions change on earlier tickets (Markdock blueprint §8.4): the runs the retro
/// cited as evidence are repeated from their starting commit with the new instructions and compared with
/// the originals. The comparison is a hint, not a proof: agents vary, and one repeat is one sample.
/// </summary>
public static partial class Evaluation
{
    public const int DefaultTickets = 3;

    /// <summary>The retro proposal an R ticket was created for.</summary>
    public static (RetroSummary Retro, RetroProposal Proposal)? ProposalFor(IEnumerable<RetroSummary> retros, string ticketId)
    {
        foreach (var retro in retros)
        {
            foreach (var decision in retro.Decisions.Values.Where(d => d.Accepted))
            {
                var created = decision.TicketId ?? (decision.Outcome is { } o && CreatedTicket().Match(o) is { Success: true } m ? m.Groups[1].Value : null);
                if (created == ticketId && retro.Finished?.Proposals.FirstOrDefault(p => p.Id == decision.ProposalId) is { } proposal)
                {
                    return (retro, proposal);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The original runs to repeat: the proposal's evidence, one run per ticket (in the retro's order), only
    /// tickets whose file still exists and runs that know where they started.
    /// </summary>
    public static IReadOnlyList<RunSummary> Originals(
        RetroProposal proposal, IEnumerable<RunSummary> runs, IEnumerable<string> existingTicketIds, int max = DefaultTickets)
    {
        var byId = runs.ToDictionary(r => r.RunId);
        var tickets = existingTicketIds.ToHashSet();
        return proposal.Evidence
            .Select(id => byId.GetValueOrDefault(id))
            .Where(r => r is { EvaluationId: null, Status: not RunStatus.Running, BaseCommit: not null, RepositoryRoot: not null } && tickets.Contains(r.TicketId))
            .Select(r => r!)
            .DistinctBy(r => r.TicketId)
            .Take(max)
            .ToList();
    }

    /// <summary>What the evaluation will cost, from what the originals cost (USD where known, else tokens).</summary>
    public static (decimal Usd, long Tokens) Estimate(IEnumerable<RunSummary> originals, int repeat) =>
        (originals.Sum(r => r.CostUsd ?? 0) * repeat, originals.Sum(r => r.Tokens) * repeat);

    /// <summary>The new instructions: .galley/instructions.md on the R ticket's branch.</summary>
    public static async Task<string?> InstructionsOnBranchAsync(string repositoryRoot, string branch)
    {
        var (exit, text, _) = await GitCli.TryRunAsync(repositoryRoot, "show", $"{branch}:{ProjectInstructions.RelativePath}");
        return exit == 0 && text.Trim().Length > 0 ? text.Replace("\r\n", "\n").Trim() : null;
    }

    public static EvaluationReport Report(EvaluationStarted started, IEnumerable<RunSummary> allRuns)
    {
        var runs = allRuns.ToList();
        var byId = runs.ToDictionary(r => r.RunId);
        var evaluated = runs.Where(r => r.EvaluationId == started.RunId).ToList();
        var rows = started.OriginalRunIds
            .Where(byId.ContainsKey)
            .Select(id => byId[id])
            .Select(original => new EvaluationRow(
                original.TicketId,
                RunMetrics.Of(original),
                evaluated.Where(r => r.TicketId == original.TicketId).OrderBy(r => r.StartedAt).Select(RunMetrics.Of).ToList()))
            .ToList();

        var expected = rows.Count * started.Repeat;
        var done = rows.Sum(r => r.Evaluated.Count(m => m.Status != RunStatus.Running));
        if (rows.Count == 0 || done < expected)
        {
            return new EvaluationReport(rows, EvaluationVerdict.Pending, $"{done} of {expected} runs finished.");
        }

        return Judge(rows);
    }

    /// <summary>
    /// Worse when fewer runs finish, pass the check or meet intent lines; better when nothing got worse and refusals,
    /// findings or met intent improved; otherwise no clear change. Averages over repeats. A measure counts
    /// only on tickets whose original run has it (early runs had no check or review to compare with).
    /// </summary>
    public static EvaluationReport Judge(IReadOnlyList<EvaluationRow> rows)
    {
        (double Before, double After) Compare(Func<RunMetrics, double> measure, Func<RunMetrics, bool> has, Func<EvaluationRow, bool>? fair = null)
        {
            var comparable = rows.Where(r => has(r.Original) && r.Evaluated.Count > 0 && fair?.Invoke(r) != false).ToList();
            return (comparable.Sum(r => measure(r.Original)), comparable.Sum(r => r.Evaluated.Average(measure)));
        }

        var finished = Compare(m => m.Status == RunStatus.Completed ? 1 : 0, _ => true);
        var check = Compare(m => m.CheckPassed == true ? 1 : 0, m => m.CheckPassed is not null);
        var met = Compare(m => m.IntentTotal == 0 ? 0 : (double)m.IntentMet / m.IntentTotal, m => m.IntentTotal > 0);
        var findings = Compare(m => m.Findings, m => m.IntentTotal > 0);
        // Refusals are recognised by the agent tool's own wording, which changes between its versions: a count
        // from another version is not comparable (a reworded message would read as "no refusals").
        static bool SameAgentVersion(EvaluationRow r) => r.Evaluated.All(m => m.AgentVersion is null || r.Original.AgentVersion is null || m.AgentVersion == r.Original.AgentVersion);
        var refusals = Compare(m => m.Refusals, _ => true, SameAgentVersion);
        var otherVersions = rows.Count(r => r.Evaluated.Count > 0 && !SameAgentVersion(r));

        static string Show((double Before, double After) x) => string.Create(CultureInfo.InvariantCulture, $"{x.Before:0.#} → {x.After:0.#}");
        var reason = $"completed {Show(finished)}, check passed {Show(check)}, intent met (share, summed) {Show(met)}, "
            + $"refused tool calls {Show(refusals)}, findings {Show(findings)}"
            + (otherVersions > 0 ? $" (refusals not compared on {otherVersions} ticket{(otherVersions == 1 ? "" : "s")}: the agent tool's version changed)" : "");

        bool Lower((double Before, double After) x) => x.After < x.Before - 0.001;
        bool Higher((double Before, double After) x) => x.After > x.Before + 0.001;
        var verdict = Lower(finished) || Lower(check) || Lower(met) ? EvaluationVerdict.Worse
            : Lower(refusals) || Lower(findings) || Higher(met) || Higher(check) || Higher(finished) ? EvaluationVerdict.Better
            : EvaluationVerdict.NoClearChange;
        return new EvaluationReport(rows, verdict, reason);
    }

    [GeneratedRegex(@"Created ticket (R-\d+)")]
    private static partial Regex CreatedTicket();
}

/// <summary>Evaluations as derived from the event log.</summary>
public sealed class EvaluationProjection
{
    private readonly Dictionary<string, EvaluationSummary> _evaluations = [];

    public void Apply(StoredEvent stored)
    {
        switch (stored.Event)
        {
            case EvaluationStarted s:
                _evaluations[s.RunId] = new EvaluationSummary(s, null);
                break;
            case EvaluationFinished f when _evaluations.TryGetValue(f.RunId, out var e):
                _evaluations[f.RunId] = e with { Finished = f };
                break;
        }
    }

    /// <summary>The latest evaluation of an R ticket in a project.</summary>
    public EvaluationSummary? Latest(string projectPath, string ticketId) =>
        _evaluations.Values
            .Where(e => e.Started.TicketId == ticketId && ProjectPaths.Same(e.Started.ProjectPath, projectPath))
            .MaxBy(e => e.Started.OccurredAt);
}
