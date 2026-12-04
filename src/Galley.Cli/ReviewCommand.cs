using Galley.Core;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Cli;

/// <summary>
/// <c>galley review</c>: reviews a finished run again. For a run whose review did not happen: it was cut off
/// by the budget, failed, or was off. The result is recorded on that run, as its review.
/// </summary>
public static class ReviewCommand
{
    private const string Usage = """
        usage: galley review <run-id> [options]

        Reviews the work of a finished run again against the ticket's intent, with its own budget, and
        records the result as that run's review. Nothing in the work is changed.

          --agent <name>    the reviewer's agent (default: the project's, else claude-code)
          --model <name>    the reviewer's model (default: the project's, else another model than the author's)
          --budget <usd>    spending limit for the review (default: 1.00; 0 = no limit)
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        string? runId = null, agent = null, model = null;
        decimal? budget = 1.00m;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--agent": agent = Value(); break;
                    case "--model": model = Value(); break;
                    case "--budget":
                        budget = Usd.TryParseLimit(Value(), out var b) ? b : throw new ArgumentException("--budget must be an amount, e.g. 1.00, or 0 for no limit");
                        break;
                    case "--help" or "-h": Console.Error.WriteLine(Usage); return 2;
                    case var option when option.StartsWith("--", StringComparison.Ordinal): throw new ArgumentException($"unknown option {option}");
                    default: runId = runId is null ? args[i] : throw new ArgumentException("one run at a time"); break;
                }
            }

            if (runId is null)
            {
                throw new ArgumentException("no run given");
            }
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"error: {e.Message}\n\n{Usage}");
            return 2;
        }

        var eventLog = await SqliteEventLog.OpenAsync(GalleyPaths.EventLog);
        var runs = new RunsProjection();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            runs.Apply(stored);
        }

        if (runs.Find(runId) is not { RepositoryRoot: { } root } run)
        {
            Console.Error.WriteLine($"error: run {runId} is not in the event log or has no worktree");
            return 2;
        }

        if (run.Status == RunStatus.Running)
        {
            Console.Error.WriteLine($"error: run {runId} is still going on; it is reviewed when it finishes");
            return 2;
        }

        if (run.Branch is not null && runs.Runs.FirstOrDefault(r => r.RunId != run.RunId && r.Branch == run.Branch && r.Status == RunStatus.Running && HostProcess.IsAlive(r)) is { } later)
        {
            Console.Error.WriteLine($"error: run {later.RunId} is working on the same branch now; a review would judge its half-done work as {runId}'s. Review when it has finished.");
            return 2;
        }

        var config = await GalleyConfig.LoadAsync(GalleyPaths.Config);
        var project = config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, root));
        agent ??= project?.ReviewAgent ?? AgentNames.ClaudeCode;
        if (!AgentNames.All.Contains(agent))
        {
            Console.Error.WriteLine($"error: unknown agent '{agent}' (known: {string.Join(", ", AgentNames.All)})");
            return 2;
        }

        // "off" is the project's standing choice for new runs; asking for a review here is asking for one.
        var wanted = model ?? (project?.ReviewModel == IntentReview.Off ? null : project?.ReviewModel);
        model = IntentReview.ReviewerModel(run.RequestedModel ?? run.Model, wanted, agent);
        if (model is null)
        {
            Console.Error.WriteLine("error: no reviewer model; give one with --model");
            return 2;
        }

        var ticketFile = (await TicketStore.LoadAsync(root)).FirstOrDefault(f => f.Ticket?.Id == run.TicketId);
        if (ticketFile?.Ticket is not { } ticket)
        {
            Console.Error.WriteLine($"error: the ticket {run.TicketId} is not in {root} any more");
            return 2;
        }

        var today = await Galley.Core.Assistant.GalleyState.LoadAsync(eventLog, GalleyPaths.Config);
        var asked = budget; // what stands on the command line, also for the queue
        string? nothingLeft = null;
        if (budget is null && AgentNames.ReportsCost(agent))
        {
            // No amount of its own: the review may use what is left of the day (no daily budget either = no limit).
            budget = today.LeftToday(DateTimeOffset.Now);
            nothingLeft = budget is < 0.05m ? "Nothing is left of today's budget; raise the daily budget (Usage screen in the app, or daily_budget_usd in projects.json)." : null;
        }

        var planned = asked is null ? 0 : DailyBudget.Planned(asked, agent, null);
        if ((nothingLeft ?? today.BudgetRefusal(planned, DateTimeOffset.Now)) is { } overBudget)
        {
            return await HeldCommand.HoldOrRefuseAsync(eventLog, config, root, overBudget,
            [
                new("review", run.TicketId, $"Review of {run.TicketId}",
                    ["review", runId, "--agent", agent, "--model", model, "--budget", (asked ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)], planned, asked is null),
            ]);
        }

        var reviewer = AgentFactory.Create(agent, config, []);
        var coordinator = new RunCoordinator(eventLog, reviewer, new GitWorktrees(GalleyPaths.Worktrees), GalleyPaths.Home, reviewer: reviewer);

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        Console.WriteLine($"reviewing {run.TicketId} ({runId}) with {agent} ({model})...");
        ReviewFinished? review;
        try
        {
            // A run of a later round is reviewed as that round: with what was said about the rounds before it.
            var before = runs.Runs.Where(r => r.Branch == run.Branch && r.Branch is not null && r.StartedAt < run.StartedAt).OrderBy(r => r.StartedAt).ToList();
            var said = before.Select(r => r.Review).OfType<ReviewFinished>().Where(r => r.Error is null).ToList();
            var earlier = said.Count > 0 ? new EarlierRounds(run.Round, said, PreviousCommit: before[^1].Commit) { Dismissed = [.. before.SelectMany(r => r.DismissedFindings).Distinct()] } : null;
            review = await coordinator.ReviewAgainAsync(run, ticket, model, budget, project?.Protected ?? [], stop.Token, earlier);
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 2;
        }

        Console.WriteLine(review switch
        {
            null => "Nothing to review: the run changed nothing, or the review was stopped.",
            { Error: { } error } => $"No review: {error}",
            _ => $"{review.Intent.Count(v => v.Status == IntentStatus.Met)}/{review.Intent.Count} intent lines met, {review.Findings.Count} findings, {review.Notes.Count} notes. {review.Summary}",
        });
        return review is { Error: null } ? 0 : 1;
    }
}
