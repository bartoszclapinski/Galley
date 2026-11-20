using System.Globalization;
using System.Text;
using Galley.Agents.ClaudeCode;
using Galley.Cli;
using Galley.Core.Events;
using Galley.Core.Runs;
using Galley.Core.Tickets;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine("""
        usage: galley run <ticket.md> [options]

          --cwd <dir>       directory the agent works in (default: current directory)
          --model <name>    model, e.g. haiku, sonnet, opus (default: Claude Code's default)
          --budget <usd>    spending limit for this run (default: 1.00)
          --allow <tool>    extra tool the agent may use without asking, e.g. "Bash(dotnet test:*)"; repeatable

        GALLEY_HOME sets where the event log lives (default: ~/.galley).
        """);
    return 2;
}

RunArguments options;
Ticket ticket;
try
{
    options = RunArguments.Parse(args[1..]);
    ticket = await TicketParser.LoadAsync(options.TicketPath);
}
catch (Exception e) when (e is FormatException or IOException or ArgumentException)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

var galleyHome = Environment.GetEnvironmentVariable("GALLEY_HOME")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".galley");
var eventLog = await SqliteEventLog.OpenAsync(Path.Combine(galleyHome, "galley.sqlite"));

var claudeOptions = new ClaudeCodeOptions();
claudeOptions = claudeOptions with { AllowedTools = [.. claudeOptions.AllowedTools, .. options.ExtraTools] };
var coordinator = new RunCoordinator(eventLog, new ClaudeCodeAdapter(claudeOptions), galleyHome);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // keep Galley alive long enough to record that the run was stopped
    if (!stop.IsCancellationRequested)
    {
        Console.Error.WriteLine("stopping...");
        stop.Cancel();
    }
};

var settings = new RunSettings
{
    WorkingDirectory = options.WorkingDirectory,
    Model = options.Model,
    MaxBudgetUsd = options.BudgetUsd,
};

var outcome = RunOutcome.Failed;
await foreach (var stored in coordinator.RunAsync(ticket, settings, stop.Token))
{
    var line = EventFormatter.Format(stored.Event);
    if (line.Length > 0)
    {
        Console.WriteLine(line);
    }

    if (stored.Event is RunFinished finished)
    {
        outcome = finished.Outcome;
    }
}

return outcome switch
{
    RunOutcome.Completed => 0,
    RunOutcome.Stopped => 130,
    _ => 1,
};

internal sealed record RunArguments(string TicketPath, string WorkingDirectory, string? Model, decimal BudgetUsd, IReadOnlyList<string> ExtraTools)
{
    public static RunArguments Parse(string[] args)
    {
        string? ticketPath = null, model = null;
        var workingDirectory = Directory.GetCurrentDirectory();
        var budget = 1.00m;
        var tools = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");

            switch (args[i])
            {
                case "--cwd": workingDirectory = Path.GetFullPath(Value()); break;
                case "--model": model = Value(); break;
                case "--budget":
                    budget = decimal.TryParse(Value(), NumberStyles.Number, CultureInfo.InvariantCulture, out var b) && b > 0
                        ? b
                        : throw new ArgumentException("--budget must be a positive number, e.g. 0.50");
                    break;
                case "--allow": tools.Add(Value()); break;
                case var arg when arg.StartsWith("--", StringComparison.Ordinal): throw new ArgumentException($"unknown option {arg}");
                case var arg: ticketPath = ticketPath is null ? arg : throw new ArgumentException("only one ticket per run"); break;
            }
        }

        if (ticketPath is null)
        {
            throw new ArgumentException("no ticket file given");
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new ArgumentException($"working directory does not exist: {workingDirectory}");
        }

        return new RunArguments(ticketPath, workingDirectory, model, budget, tools);
    }
}
