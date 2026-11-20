using System.Globalization;
using System.Text;
using Galley.Agents.ClaudeCode;
using Galley.Cli;
using Galley.Core;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;
using Galley.Core.Tickets;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine("""
        usage: galley run <ticket.md> [<ticket.md> ...] [options]

        Each ticket runs in its own git worktree on its own branch (galley/<run-id>);
        several tickets run in parallel. Your working directory and branches stay untouched.

          --cwd <dir>       the project (a git repository) to work on (default: current directory)
          --base <ref>      where run branches start (default: the project's current HEAD)
          --model <name>    model, e.g. haiku, sonnet, opus (default: Claude Code's default)
          --budget <usd>    spending limit per run (default: 1.00)
          --allow <tool>    extra tool the agent may use without asking, e.g. "Bash(dotnet test:*)"; repeatable

        GALLEY_HOME sets where Galley keeps its data (default: ~/.galley).
        """);
    return 2;
}

RunArguments options;
List<Ticket> tickets = [];
try
{
    options = RunArguments.Parse(args[1..]);
    foreach (var path in options.TicketPaths)
    {
        tickets.Add(await TicketParser.LoadAsync(path));
    }
}
catch (Exception e) when (e is FormatException or IOException or ArgumentException)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

var eventLog = await SqliteEventLog.OpenAsync(GalleyPaths.EventLog);
var claudeOptions = new ClaudeCodeOptions();
claudeOptions = claudeOptions with { AllowedTools = [.. claudeOptions.AllowedTools, .. options.ExtraTools] };
var coordinator = new RunCoordinator(
    eventLog,
    new ClaudeCodeAdapter(claudeOptions),
    new GitWorktrees(GalleyPaths.Worktrees),
    GalleyPaths.Home);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // keep Galley alive long enough to commit and record that the runs were stopped
    if (!stop.IsCancellationRequested)
    {
        Console.Error.WriteLine("stopping...");
        stop.Cancel();
    }
};

var settings = new RunSettings
{
    WorkingDirectory = options.WorkingDirectory,
    BaseRef = options.BaseRef,
    Model = options.Model,
    MaxBudgetUsd = options.BudgetUsd,
};

var output = new object();
var showPrefix = tickets.Count > 1;

async Task<RunOutcome> RunOneAsync(Ticket ticket)
{
    var outcome = RunOutcome.Failed;
    var prefix = showPrefix ? $"[{ticket.Id}] " : "";
    await foreach (var stored in coordinator.RunAsync(ticket, settings, stop.Token))
    {
        var text = EventFormatter.Format(stored.Event);
        if (text.Length > 0)
        {
            var lines = string.Join("\n", text.Split('\n').Select(line => prefix + line));
            lock (output)
            {
                Console.WriteLine(lines);
            }
        }

        if (stored.Event is RunFinished finished)
        {
            outcome = finished.Outcome;
        }
    }

    return outcome;
}

var outcomes = await Task.WhenAll(tickets.Select(RunOneAsync));

return outcomes.All(o => o == RunOutcome.Completed) ? 0
    : outcomes.Any(o => o == RunOutcome.Stopped) ? 130
    : 1;

internal sealed record RunArguments(
    IReadOnlyList<string> TicketPaths,
    string WorkingDirectory,
    string? BaseRef,
    string? Model,
    decimal BudgetUsd,
    IReadOnlyList<string> ExtraTools)
{
    public static RunArguments Parse(string[] args)
    {
        string? model = null, baseRef = null;
        var tickets = new List<string>();
        var workingDirectory = Directory.GetCurrentDirectory();
        var budget = 1.00m;
        var tools = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");

            switch (args[i])
            {
                case "--cwd": workingDirectory = Path.GetFullPath(Value()); break;
                case "--base": baseRef = Value(); break;
                case "--model": model = Value(); break;
                case "--budget":
                    budget = decimal.TryParse(Value(), NumberStyles.Number, CultureInfo.InvariantCulture, out var b) && b > 0
                        ? b
                        : throw new ArgumentException("--budget must be a positive number, e.g. 0.50");
                    break;
                case "--allow": tools.Add(Value()); break;
                case var arg when arg.StartsWith("--", StringComparison.Ordinal): throw new ArgumentException($"unknown option {arg}");
                case var arg: tickets.Add(arg); break;
            }
        }

        if (tickets.Count == 0)
        {
            throw new ArgumentException("no ticket file given");
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new ArgumentException($"working directory does not exist: {workingDirectory}");
        }

        return new RunArguments(tickets, workingDirectory, baseRef, model, budget, tools);
    }
}
