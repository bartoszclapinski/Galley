using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Tickets;

namespace Galley.Core.Runs;

/// <summary>Where a ticket stands, derived from its runs.</summary>
public enum TicketState
{
    /// <summary>The last run finished successfully; its result waits for the owner's judgement.</summary>
    NeedsYou,

    /// <summary>A pull request is open for the ticket's branch; waiting for the owner to merge, send back or drop.</summary>
    InReview,
    Running,
    Planned,
    Failed,
    Stopped,

    /// <summary>The last run is still "running" in the log but its host process is gone.</summary>
    Abandoned,

    /// <summary>Merged.</summary>
    Done,

    Dropped,
}

/// <summary>One ticket in a project's plan.</summary>
public sealed record PlanItem
{
    public required string TicketId { get; init; }
    public required string Title { get; init; }
    public required TicketState State { get; init; }

    /// <summary>The ticket file, or null when only runs remember the ticket (file removed or never in the backlog).</summary>
    public string? SourcePath { get; init; }

    /// <summary>The ticket's Intent lines (empty when the ticket file is gone).</summary>
    public IReadOnlyList<string> Intent { get; init; } = [];

    public RunSummary? LatestRun { get; init; }
    public int RunCount { get; init; }
    public decimal TotalCostUsd { get; init; }

    /// <summary>The pull request of the latest run's branch, opened in this or an earlier round.</summary>
    public int? PullRequestNumber { get; init; }
    public string? PullRequestUrl { get; init; }

    /// <summary>The latest decision about the ticket, if it still applies (made after the latest run started).</summary>
    public TicketDecided? Decision { get; init; }
}

public static class Plan
{
    /// <summary>
    /// Builds a project's plan from its ticket files and its runs. Tickets that only appear in runs
    /// are included too, so nothing that ever ran disappears from view.
    /// </summary>
    public static IReadOnlyList<PlanItem> Build(
        IEnumerable<TicketFile> ticketFiles,
        IEnumerable<RunSummary> projectRuns,
        Func<RunSummary, bool> isHostAlive)
    {
        var runsByTicket = projectRuns
            .Where(r => r.EvaluationId is null) // evaluation runs only test an instructions change
            .GroupBy(r => r.TicketId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.StartedAt).ToList());

        var items = new Dictionary<string, PlanItem>();
        foreach (var file in ticketFiles)
        {
            if (file.Ticket is { } ticket && !items.ContainsKey(ticket.Id))
            {
                items[ticket.Id] = Item(ticket.Id, ticket.Title, file.Path, runsByTicket.GetValueOrDefault(ticket.Id), isHostAlive)
                    with { Intent = ticket.Intent };
            }
        }

        foreach (var (ticketId, runs) in runsByTicket)
        {
            if (!items.ContainsKey(ticketId))
            {
                items[ticketId] = Item(ticketId, runs[^1].TicketTitle, null, runs, isHostAlive);
            }
        }

        return items.Values.ToList();
    }

    /// <summary>Runs that belong to a project: started for it, or worktrees of its repository.</summary>
    public static bool BelongsTo(RunSummary run, string projectPath) =>
        ProjectPaths.Same(run.RepositoryRoot ?? run.WorkingDirectory, projectPath);

    public static TicketState StateOf(RunSummary? latest, Func<RunSummary, bool> isHostAlive) =>
        StateOf(latest, isHostAlive, decision: null, hasPullRequest: false);

    private static TicketState StateOf(RunSummary? latest, Func<RunSummary, bool> isHostAlive, TicketDecided? decision, bool hasPullRequest) =>
        (latest?.Status, decision?.Decision) switch
        {
            (null, _) => TicketState.Planned,
            (RunStatus.Running, _) => isHostAlive(latest!) ? TicketState.Running : TicketState.Abandoned,
            (_, TicketDecision.Merged) => TicketState.Done,
            (_, TicketDecision.Dropped) => TicketState.Dropped,
            (RunStatus.Completed, _) => hasPullRequest ? TicketState.InReview : TicketState.NeedsYou,
            (RunStatus.Stopped, _) => TicketState.Stopped,
            _ => TicketState.Failed,
        };

    private static PlanItem Item(string ticketId, string title, string? sourcePath, List<RunSummary>? runs, Func<RunSummary, bool> isHostAlive)
    {
        var latest = runs?[^1];

        // A PR belongs to a branch; later rounds on the same branch share it.
        var pullRequest = runs?
            .Where(r => r.PullRequestNumber is not null && r.Branch == latest!.Branch)
            .LastOrDefault();

        // Decisions are about the ticket; only one made after the latest run started still applies.
        var decision = runs?
            .Select(r => r.Decision)
            .Where(d => d is not null && d.OccurredAt >= latest!.StartedAt)
            .OrderBy(d => d!.OccurredAt)
            .LastOrDefault();

        return new PlanItem
        {
            TicketId = ticketId,
            Title = title,
            State = StateOf(latest, isHostAlive, decision, pullRequest is not null),
            SourcePath = sourcePath,
            LatestRun = latest,
            RunCount = runs?.Count ?? 0,
            TotalCostUsd = runs?.Sum(r => r.CostOrEstimateUsd(isHostAlive)) ?? 0,
            PullRequestNumber = pullRequest?.PullRequestNumber,
            PullRequestUrl = pullRequest?.PullRequestUrl,
            Decision = decision,
        };
    }
}

/// <summary>Spending: runs (with their reviews) plus what else cost money, e.g. retros and the Assistant.</summary>
/// <param name="EstimatedTodayUsd">The part of today's spending that is an estimate (see <see cref="RunSummary.EstimatedCostUsd"/>).</param>
public sealed record CostSummary(decimal TodayUsd, decimal Last7DaysUsd, decimal EstimatedTodayUsd = 0)
{
    /// <param name="isHostAlive">Tells a run still working from one whose Galley process is gone; null: every run in the log as "running" still works.</param>
    public static CostSummary Of(IEnumerable<RunSummary> runs, DateTimeOffset now, TimeZoneInfo zone, IEnumerable<(DateTimeOffset At, decimal Usd)>? other = null, Func<RunSummary, bool>? isHostAlive = null)
    {
        isHostAlive ??= _ => true;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        decimal day = 0, week = 0, estimated = 0;
        var all = runs.ToList();
        // Each amount on the day it was reported; a run without dated reports (an older log) on the day it started.
        var spent = all.SelectMany(r => r.Spending.Count > 0 ? r.Spending : [(r.StartedAt, r.CostUsd ?? 0)]);
        // A run that ended without reporting its cost counts its whole budget, on the day it ended.
        var estimates = all.Where(r => r.EstimatedCostUsd(isHostAlive) is not null).Select(r => (At: r.FinishedAt ?? r.LastEventAt, Usd: r.EstimatedCostUsd(isHostAlive)!.Value)).ToList();
        foreach (var (at, cost) in spent.Concat(estimates).Concat(other ?? []))
        {
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
            if (date == today)
            {
                day += cost;
            }

            if (date > today.AddDays(-7) && date <= today)
            {
                week += cost;
            }
        }

        estimated = estimates.Where(e => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.At, zone).DateTime) == today).Sum(e => e.Usd);
        return new CostSummary(day, week, estimated);
    }

    /// <summary>What retros and the Assistant cost: they count toward the daily budget like runs do.</summary>
    public static IEnumerable<(DateTimeOffset At, decimal Usd)> Other(Galley.Core.Retro.RetroProjection retros, Galley.Core.Assistant.AssistantProjection assistant) =>
        retros.Retros.Where(r => r.Finished?.CostUsd is not null).Select(r => (r.StartedAt, r.Finished!.CostUsd!.Value))
            .Concat(assistant.Conversations.SelectMany(c => c.Messages).Where(m => m.CostUsd is not null).Select(m => (m.OccurredAt, m.CostUsd!.Value)));
}
