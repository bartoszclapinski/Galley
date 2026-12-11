using System.Globalization;
using Galley.Core;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Retro;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Cli;

/// <summary><c>galley evaluate</c>: try an accepted instructions change on the earlier tickets that showed the problem.</summary>
public static class EvaluateCommand
{
    private const string Usage = """
        usage: galley evaluate --ticket <R-nnn> [options]

        Takes the new .galley/instructions.md from the branch of the R ticket (an accepted retro proposal),
        repeats the runs the retro cited as evidence from their starting commit with those instructions,
        and compares them with the originals: check, intent lines met, findings, refused tools, cost.
        The repeated runs get their own worktrees and branches and never become part of the plan.

          --cwd <dir>       the project (default: current directory)
          --ticket <id>     the R ticket whose instructions change is evaluated
          --tickets <n>     how many earlier tickets (default: 3)
          --repeat <n>      runs per ticket (default: 1; more is a better sample and costs more)
          --budget <usd>    spending limit per run (default: the project's budget, else 1.00)
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        string projectPath = Directory.GetCurrentDirectory();
        string? ticketId = null;
        int tickets = Evaluation.DefaultTickets, repeat = 1;
        decimal? budget = null;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                int Count() => int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 10
                    ? n : throw new ArgumentException($"{args[i - 1]} must be a number from 1 to 10");
                switch (args[i])
                {
                    case "--cwd": projectPath = Path.GetFullPath(Value()); break;
                    case "--ticket": ticketId = Value(); break;
                    case "--tickets": tickets = Count(); break;
                    case "--repeat": repeat = Count(); break;
                    case "--budget":
                        budget = Galley.Core.Runs.Usd.TryParse(Value(), out var b)
                            ? b : throw new ArgumentException("--budget must be a positive number");
                        break;
                    case "--help" or "-h": Console.Error.WriteLine(Usage); return 2;
                    default: throw new ArgumentException($"unknown option {args[i]}");
                }
            }

            _ = ticketId ?? throw new ArgumentException("--ticket is required");
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"error: {e.Message}\n\n{Usage}");
            return 2;
        }

        var eventLog = await SqliteEventLog.OpenAsync(GalleyPaths.EventLog);
        var projection = new RunsProjection();
        var retros = new RetroProjection();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            projection.Apply(stored);
            retros.Apply(stored);
        }

        var runs = projection.Runs.Where(r => Plan.BelongsTo(r, projectPath)).ToList();
        string? Fail(string message)
        {
            Console.Error.WriteLine($"error: {message}");
            return null;
        }

        if (Evaluation.ProposalFor(retros.Retros, ticketId) is not var (_, proposal))
        {
            Fail($"{ticketId} was not created from a retro proposal");
            return 2;
        }

        var changeRun = runs.Where(r => r.TicketId == ticketId && r.EvaluationId is null && r.Branch is not null && r.Commit is not null)
            .MaxBy(r => r.StartedAt);
        if (changeRun is null)
        {
            Fail($"{ticketId} has no run with committed changes yet; run it first");
            return 2;
        }

        var instructions = await Evaluation.InstructionsOnBranchAsync(changeRun.RepositoryRoot!, changeRun.Branch!);
        if (instructions is null)
        {
            Fail($"the branch {changeRun.Branch} has no {ProjectInstructions.RelativePath}");
            return 2;
        }

        var ticketFiles = (await TicketStore.LoadAsync(projectPath)).Where(f => f.Ticket is not null).ToList();
        var originals = Evaluation.Originals(proposal, runs, ticketFiles.Select(f => f.Ticket!.Id), tickets);
        if (originals.Count == 0)
        {
            Fail("none of the proposal's evidence runs can be repeated (their tickets are gone or they do not know where they started)");
            return 2;
        }

        var config = await GalleyConfig.LoadAsync(GalleyPaths.Config);
        var project = config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, projectPath));
        var reviewAgent = project?.ReviewAgent ?? AgentNames.ClaudeCode;
        var today = await Galley.Core.Assistant.GalleyState.LoadAsync(eventLog, GalleyPaths.Config);
        // "budget_usd": 0 in a project means no amount of its own. It is never passed on as a limit of zero (the
        // agent would stop at once and nothing would be reviewed): the repeats share what is left of the day instead.
        decimal? perRun = (budget ?? project?.BudgetUsd) is { } own ? (own > 0 ? own : null) : 1.00m;
        var openBudget = perRun is null;
        string? nothingLeft = null;
        if (openBudget && today.LeftToday(DateTimeOffset.Now) is { } left)
        {
            perRun = Math.Floor(left / (originals.Count * repeat) * 100) / 100;
            nothingLeft = perRun < 0.05m ? "Too little is left of today's budget to repeat these runs; raise the daily budget (Usage screen in the app, or daily_budget_usd in projects.json)." : null;
        }

        var plannedUsd = openBudget ? 0 : originals.Sum(o => DailyBudget.Planned(perRun, o.Agent, reviewAgent)) * repeat;
        if ((nothingLeft ?? today.BudgetRefusal(plannedUsd, DateTimeOffset.Now)) is { } overBudget)
        {
            return await HeldCommand.HoldOrRefuseAsync(eventLog, config, projectPath, overBudget,
            [
                new("evaluation", ticketId, $"Evaluation of {ticketId}",
                [
                    "evaluate", "--cwd", projectPath, "--ticket", ticketId!, "--tickets", tickets.ToString(CultureInfo.InvariantCulture),
                    "--repeat", repeat.ToString(CultureInfo.InvariantCulture),
                    .. budget is { } typed ? (string[])["--budget", typed.ToString(CultureInfo.InvariantCulture)] : [],
                ], plannedUsd, openBudget),
            ]);
        }

        var started = new EvaluationStarted
        {
            RunId = $"eval-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
            ProjectPath = projectPath,
            TicketId = ticketId,
            InstructionsBranch = changeRun.Branch!,
            InstructionsVersion = ProjectInstructions.VersionOf(instructions),
            OriginalRunIds = originals.Select(r => r.RunId).ToList(),
            Repeat = repeat,
            HostProcessId = Environment.ProcessId,
        };
        await eventLog.AppendAsync(started);
        var (usd, tokens) = Evaluation.Estimate(originals, repeat);
        Console.WriteLine($"evaluation {started.RunId}: instructions {started.InstructionsVersion} from {changeRun.Branch}");
        Console.WriteLine($"  {originals.Count} tickets x {repeat}: {string.Join(", ", originals.Select(r => r.TicketId))} (originals cost ${usd.ToString("0.00", CultureInfo.InvariantCulture)}, {tokens} tokens)");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        async Task RepeatAsync(RunSummary original)
        {
            var ticket = await TicketParser.LoadAsync(ticketFiles.First(f => f.Ticket!.Id == original.TicketId).Path);
            var agent = original.Agent;
            var coordinator = new RunCoordinator(
                eventLog,
                AgentFactory.Create(agent, config, project?.Allow ?? []),
                new GitWorktrees(GalleyPaths.Worktrees),
                GalleyPaths.Home,
                reviewer: AgentFactory.Create(reviewAgent, config, []));
            var minutes = project?.TimeLimitMinutes ?? AgentNames.DefaultTimeLimitMinutes(agent);
            var profile = config.FindProfile(original.Profile); // as the original had it, or the two could not be compared
            var settings = new RunSettings
            {
                WorkingDirectory = projectPath,
                BaseRef = original.BaseCommit,
                Model = original.RequestedModel,
                MaxBudgetUsd = perRun,
                Check = project?.Check,
                Setup = project?.Setup,
                ReviewModel = IntentReview.ReviewerModel(original.RequestedModel, project?.ReviewModel, reviewAgent),
                TimeLimit = minutes is > 0 and var m ? TimeSpan.FromMinutes(m) : null, // 0 = no time limit
                InstructionsOverride = instructions,
                Profile = profile,
                Skills = Galley.Core.Skills.SkillLibrary.Pick(Galley.Core.Skills.SkillLibrary.Load(GalleyPaths.Home), profile?.Skills ?? []).Found,
                EvaluationId = started.RunId,
            };

            await foreach (var stored in coordinator.RunAsync(ticket, settings, stop.Token))
            {
                if (stored.Event is RunFinished finished)
                {
                    Console.WriteLine($"  [{original.TicketId}] {finished.Outcome.ToString().ToLowerInvariant()}{(finished.Error is null ? "" : $" ({finished.Error})")}");
                }
            }
        }

        string? error = null;
        try
        {
            await Task.WhenAll(originals.SelectMany(o => Enumerable.Repeat(o, repeat)).Select(RepeatAsync));
        }
        catch (Exception e) when (e is IOException or FormatException or GitException)
        {
            error = e.Message;
        }

        await eventLog.AppendAsync(new EvaluationFinished { RunId = started.RunId, Error = error ?? (stop.IsCancellationRequested ? "Stopped." : null) });

        var after = new RunsProjection();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            after.Apply(stored);
        }

        var report = Evaluation.Report(started, after.Runs);
        Console.WriteLine(Format(report));
        return error is null ? 0 : 1;
    }

    public static string Format(EvaluationReport report)
    {
        var lines = new List<string> { "", $"verdict: {report.Verdict} — {report.Reason}" };
        foreach (var row in report.Rows)
        {
            lines.Add($"  {row.TicketId}: original {Describe(row.Original)}");
            lines.AddRange(row.Evaluated.Select(m => $"  {"",-6}  new      {Describe(m)}"));
        }

        return string.Join("\n", lines);
    }

    private static string Describe(RunMetrics m) => string.Create(CultureInfo.InvariantCulture,
        $"{m.Status.ToString().ToLowerInvariant()}, check {(m.CheckPassed is null ? "-" : m.CheckPassed.Value ? "passed" : "FAILED")}, intent {m.IntentMet}/{m.IntentTotal}, findings {m.Findings}, refused tools {m.Refusals}, failed tools {m.ToolErrors}, {(m.CostUsd is { } c ? "$" + c.ToString("0.000", CultureInfo.InvariantCulture) : m.Tokens + " tokens")}");
}
