using System.Globalization;
using Galley.Core;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Retro;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Cli;

/// <summary><c>galley retro</c>: a retrospective of a project's runs since the last retro.</summary>
public static class RetroCommand
{
    private const string Usage = """
        usage: galley retro [options]

        Looks at the project's runs since the last retro (rounds, notes, checks, reviews, decisions,
        refused tools, failures), names a cause for each failure and proposes at most three changes:
        to the project's agent instructions (.galley/instructions.md), its settings or the process.
        Nothing is changed: accept or reject each proposal in the desktop app.

          --cwd <dir>       the project (default: current directory)
          --agent <name>    claude-code or cursor (default: claude-code)
          --model <name>    the model (default: a strong one: opus, or claude-opus-5-5-high on cursor)
          --budget <usd>    spending limit (default: 2.00; 0 = what is left of today's budget, or no limit)
          --all             look at every run, not only those since the last retro
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        string projectPath = Directory.GetCurrentDirectory(), agent = AgentNames.ClaudeCode;
        string? model = null;
        decimal? budget = 2.00m;
        var all = false;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--cwd": projectPath = Path.GetFullPath(Value()); break;
                    case "--agent": agent = Value(); break;
                    case "--model": model = Value(); break;
                    case "--budget":
                        budget = Galley.Core.Runs.Usd.TryParseLimit(Value(), out var b)
                            ? b : throw new ArgumentException("--budget must be an amount, e.g. 2.00, or 0 for no limit");
                        break;
                    case "--all": all = true; break;
                    case "--help" or "-h": Console.Error.WriteLine(Usage); return 2;
                    default: throw new ArgumentException($"unknown option {args[i]}");
                }
            }

            if (!AgentNames.All.Contains(agent))
            {
                throw new ArgumentException($"unknown agent '{agent}'");
            }
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"error: {e.Message}\n\n{Usage}");
            return 2;
        }

        var eventLog = await SqliteEventLog.OpenAsync(GalleyPaths.EventLog);
        var runs = new RunsProjection();
        var retros = new RetroProjection();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            runs.Apply(stored);
            retros.Apply(stored);
        }

        var projectRuns = runs.Runs.Where(r => Plan.BelongsTo(r, projectPath)).ToList();
        var material = RetroEvidence.RunsSince(projectRuns, all ? null : retros.LastFinished(projectPath));
        if (material.Count == 0)
        {
            Console.WriteLine(all ? "This project has no finished runs yet." : "No finished runs since the last retro; use --all to look at every run.");
            return 0;
        }

        var intent = (await TicketStore.LoadAsync(projectPath))
            .Where(f => f.Ticket is not null)
            .GroupBy(f => f.Ticket!.Id)
            .ToDictionary(g => g.Key, g => g.First().Ticket!.Intent);

        var config = await GalleyConfig.LoadAsync(GalleyPaths.Config);
        var today = await Galley.Core.Assistant.GalleyState.LoadAsync(eventLog, GalleyPaths.Config);
        var asked = budget; // what stands on the command line, also for the queue
        string? nothingLeft = null;
        if (budget is null && AgentNames.ReportsCost(agent))
        {
            // No amount of its own: the retro may use what is left of the day (no daily budget either = no limit).
            budget = today.LeftToday(DateTimeOffset.Now);
            nothingLeft = budget is < 0.05m ? "Nothing is left of today's budget; raise the daily budget (Usage screen in the app, or daily_budget_usd in projects.json)." : null;
        }

        var planned = asked is null ? 0 : DailyBudget.Planned(asked, agent, null);
        if ((nothingLeft ?? today.BudgetRefusal(planned, DateTimeOffset.Now)) is { } overBudget)
        {
            return await HeldCommand.HoldOrRefuseAsync(eventLog, config, projectPath, overBudget,
            [
                new("retro", null, $"Retro of {Path.GetFileName(Path.TrimEndingDirectorySeparator(projectPath))}",
                [
                    "retro", "--cwd", projectPath, "--agent", agent, .. model is null ? (string[])[] : ["--model", model],
                    "--budget", (asked ?? 0).ToString(CultureInfo.InvariantCulture), .. all ? (string[])["--all"] : [],
                ], planned, asked is null),
            ]);
        }

        model ??= agent == AgentNames.Cursor ? IntentReview.CursorDefaultReviewer : "opus";
        var runner = new RetroRunner(eventLog, AgentFactory.Create(agent, config, []), GalleyPaths.Home);

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        Console.WriteLine($"retro of {material.Count} runs ({material.Select(r => r.TicketId).Distinct().Count()} tickets) with {agent} ({model})...");
        await foreach (var e in runner.RunAsync(projectPath, material, intent, model, budget, stop.Token))
        {
            if (e is RetroFinished finished)
            {
                Console.WriteLine(Format(finished));
                return finished.Error is null ? 0 : 1;
            }
        }

        return 1;
    }

    public static string Format(RetroFinished retro)
    {
        if (retro.Error is not null)
        {
            return $"retro failed: {retro.Error}";
        }

        var lines = new List<string>
        {
            $"retro {retro.RunId} ({retro.Model ?? retro.Agent}, {(retro.CostUsd is { } c ? "$" + c.ToString("0.000", CultureInfo.InvariantCulture) : $"{retro.Tokens} tokens")})",
            retro.Summary ?? "",
            "",
            "causes:",
        };
        lines.AddRange(retro.Causes.GroupBy(c => c.Cause).OrderByDescending(g => g.Count())
            .Select(g => $"  {Snake(g.Key)} x{g.Count()}: {string.Join("; ", g.Select(c => $"{c.TicketId} {c.Note}"))}"));
        foreach (var p in retro.Proposals)
        {
            lines.Add("");
            lines.Add($"{p.Id} [{p.Layer.ToString().ToLowerInvariant()}{(p.Cause is { } cause ? ", " + Snake(cause) : "")}] {p.Title}{(p.WeakEvidence ? "  (weak evidence)" : "")}");
            if (p.Setting is { } s)
            {
                lines.Add($"  setting: {s.Op} {s.Key} {s.Value}");
            }

            lines.Add("  " + p.Change.Replace("\n", "\n  "));
            lines.Add($"  evidence: {string.Join(", ", p.Evidence)}");
            lines.Add($"  expected: {p.ExpectedEffect}");
        }

        return string.Join("\n", lines);
    }

    private static string Snake(FailureCauseKind kind) =>
        string.Concat(kind.ToString().Select((ch, i) => char.IsUpper(ch) && i > 0 ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
}
