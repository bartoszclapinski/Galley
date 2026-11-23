using System.Globalization;
using System.Text;
using Galley.Cli;
using Galley.Core;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (args.Length >= 1 && args[0] == "retro")
{
    return await RetroCommand.RunAsync(args[1..]);
}

if (args.Length >= 1 && args[0] == "clean")
{
    return await CleanCommand.RunAsync(args[1..]);
}

if (args.Length >= 1 && args[0] == "ask")
{
    return await AskCommand.RunAsync(args[1..]);
}

if (args.Length >= 2 && args[0] == "path" && args[1] is "add" or "remove")
{
    // Used by the installer and the uninstaller: the folder of this galley.exe on the user's PATH, or off it.
    try
    {
        Console.WriteLine(Galley.Core.Updates.UserPath.Set(AppContext.BaseDirectory, present: args[1] == "add"));
        return 0;
    }
    catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException or IOException)
    {
        Console.Error.WriteLine($"error: {e.Message}");
        return 1;
    }
}

if (args.Length >= 1 && args[0] == "mcp")
{
    return await McpCommand.RunAsync();
}

if (args.Length >= 1 && args[0] == "evaluate")
{
    return await EvaluateCommand.RunAsync(args[1..]);
}

if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine("""
        usage: galley run <ticket.md> [<ticket.md> ...] [options]
               galley retro [options]   (see galley retro --help)
               galley evaluate --ticket <R-nnn> [options]   (see galley evaluate --help)
               galley ask [--conversation <id>] <message>   (the Assistant; see galley ask --help)
               galley mcp   (Galley as an MCP server on stdio, for agents)
               galley clean [--cwd <dir>] [--yes]   (remove worktrees of finished tickets; lists first)

        Each ticket runs in its own git worktree on its own branch (galley/<run-id>);
        several tickets run in parallel. Your working directory and branches stay untouched.

          --cwd <dir>       the project (a git repository) to work on (default: current directory)
          --base <ref>      where run branches start (default: the project's current HEAD)
          --agent <name>    claude-code or cursor (default: the project's agent, else claude-code)
          --model <name>    model, e.g. haiku, sonnet, opus; composer-2.5 for cursor (default: the agent's default)
          --budget <usd>    spending limit per run (default: 1.00; Cursor reports no cost, see --time-limit)
          --time-limit <min>  longest the agent may work (default: 20 for cursor, none for claude-code)
          --allow <tool>    extra tool the agent may use without asking, e.g. "Bash(dotnet test:*)"; repeatable
          --review-agent <name>  the reviewer's agent (default: the project's review_agent, else claude-code)
          --review-model <name>  the reviewer's model, or "off" (default: the project's review_model,
                            else a different model than the author's)

        Sending work back (one ticket):
          --continue <run-id>  continue that run's work on the same branch and worktree (next round)
          --note <text>        the owner's note for the agent
          --merge-base         first merge the latest base branch into the run's branch (to resolve PR conflicts)

        After a completed run, the project's "check" command and a reviewer on another model run
        automatically, as set for the project in projects.json ("check", "review_model").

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
var pullRequests = new GitHubPullRequests();

ContinueRun? resume = null;
string? previousAgent = null;
if (options.ContinueRunId is { } previousRunId)
{
    if (tickets.Count != 1)
    {
        Console.Error.WriteLine("error: --continue takes exactly one ticket");
        return 2;
    }

    var projection = new RunsProjection();
    await foreach (var stored in eventLog.ReadAfterAsync(0))
    {
        projection.Apply(stored);
    }

    if (projection.Find(previousRunId) is not { RepositoryRoot: { } root, WorktreePath: { } path, Branch: { } branch, BaseRef: { } baseRef, BaseCommit: { } baseCommit } previous)
    {
        Console.Error.WriteLine($"error: run {previousRunId} is not in the event log or has no worktree");
        return 2;
    }

    if (previous.TicketId != tickets[0].Id)
    {
        Console.Error.WriteLine($"error: run {previousRunId} belongs to ticket {previous.TicketId}, not {tickets[0].Id}");
        return 2;
    }

    // Older runs (or runs started from a detached commit) do not know their base branch;
    // to merge the base, fall back to the repository's default branch on GitHub.
    var baseBranch = previous.BaseBranch;
    if (baseBranch is null && options.MergeBase)
    {
        baseBranch = (await pullRequests.RepositoryAsync(root))?.DefaultBranch;
        if (baseBranch is null)
        {
            Console.Error.WriteLine("error: --merge-base needs a base branch, and this repository has no GitHub default branch");
            return 2;
        }
    }

    previousAgent = previous.Agent;
    var sameBranch = projection.Runs.Where(r => r.Branch == branch).ToList();
    if (sameBranch.FirstOrDefault(r => r.Status == RunStatus.Running && HostProcess.IsAlive(r)) is { } live)
    {
        Console.Error.WriteLine($"error: run {live.RunId} is still working on this branch; two agents cannot share a worktree");
        return 2;
    }

    resume = new ContinueRun
    {
        PreviousRunId = previousRunId,
        Workspace = new RunWorkspace(root, path, branch, baseRef, baseCommit, baseBranch),
        Round = sameBranch.Max(r => r.Round) + 1,
        Note = options.Note,
        MergeBaseBranch = options.MergeBase,
        PushWhenDone = sameBranch.Any(r => r.PullRequestNumber is not null),
        PreviousCheck = previous.Check,
        PreviousReview = previous.Review,
    };
}

var config = await GalleyConfig.LoadAsync(GalleyPaths.Config);
var projectPath = resume?.Workspace.RepositoryRoot ?? options.WorkingDirectory;
var project = config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, projectPath));

// A later round keeps the agent of the round it continues, unless told otherwise.
var agent = options.Agent ?? previousAgent ?? project?.Agent ?? AgentNames.ClaudeCode;
var reviewAgent = options.ReviewAgent ?? project?.ReviewAgent ?? AgentNames.ClaudeCode;
foreach (var name in (string[])[agent, reviewAgent])
{
    if (!AgentNames.All.Contains(name))
    {
        Console.Error.WriteLine($"error: unknown agent '{name}' (known: {string.Join(", ", AgentNames.All)})");
        return 2;
    }
}

IAgentAdapter Adapter(string name) => AgentFactory.Create(name, config, options.ExtraTools);

// The daily budget: going over it is the owner's decision, so no run starts past it, whoever asked for the run.
var reviewerModel = IntentReview.ReviewerModel(options.Model, options.ReviewModel ?? project?.ReviewModel, reviewAgent);
var plannedUsd = DailyBudget.Planned(options.BudgetUsd, agent, reviewerModel is null ? null : reviewAgent) * tickets.Count;
if ((await Galley.Core.Assistant.GalleyState.LoadAsync(eventLog, GalleyPaths.Config)).BudgetRefusal(plannedUsd, DateTimeOffset.Now) is { } overBudget)
{
    Console.Error.WriteLine($"error: {overBudget}");
    return 3;
}

var timeLimitMinutes = options.TimeLimitMinutes ?? project?.TimeLimitMinutes ?? AgentNames.DefaultTimeLimitMinutes(agent);

var coordinator = new RunCoordinator(
    eventLog,
    Adapter(agent),
    new GitWorktrees(GalleyPaths.Worktrees),
    GalleyPaths.Home,
    pullRequests: pullRequests,
    reviewer: Adapter(reviewAgent));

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
    Continue = resume,
    Check = project?.Check,
    Protected = project?.Protected ?? [],
    ReviewModel = reviewerModel,
    TimeLimit = timeLimitMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null,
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
    IReadOnlyList<string> ExtraTools,
    string? ContinueRunId,
    string? Note,
    bool MergeBase,
    string? ReviewModel,
    string? Agent,
    string? ReviewAgent,
    int? TimeLimitMinutes)
{
    public static RunArguments Parse(string[] args)
    {
        string? model = null, baseRef = null, continueRunId = null, note = null, reviewModel = null, agent = null, reviewAgent = null;
        int? timeLimit = null;
        var mergeBase = false;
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
                    budget = Galley.Core.Runs.Usd.TryParse(Value(), out var b)
                        ? b
                        : throw new ArgumentException("--budget must be a positive number, e.g. 0.50");
                    break;
                case "--allow": tools.Add(Value()); break;
                case "--continue": continueRunId = Value(); break;
                case "--note": note = Value(); break;
                case "--merge-base": mergeBase = true; break;
                case "--review-model": reviewModel = Value(); break;
                case "--agent": agent = Value(); break;
                case "--review-agent": reviewAgent = Value(); break;
                case "--time-limit":
                    timeLimit = int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t > 0
                        ? t
                        : throw new ArgumentException("--time-limit must be a whole number of minutes, e.g. 20");
                    break;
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

        return new RunArguments(tickets, workingDirectory, baseRef, model, budget, tools, continueRunId, note, mergeBase, reviewModel, agent, reviewAgent, timeLimit);
    }
}
