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

if (args.Length >= 1 && args[0] == "review")
{
    return await ReviewCommand.RunAsync(args[1..]);
}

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
          --branch <name>   the name of the ticket's branch (one ticket only; default: the project's pattern,
                            "branch_pattern" in projects.json, else galley/<ticket>-<title>)
          --budget 0        no amount of its own: the run may use what is left of today's budget, without
                            holding it back from other runs; without a daily budget, nothing limits it
          --base <ref>      where run branches start (default: the project's base branch as it is on origin now,
                            see "base_branch" in projects.json; without an origin, the current HEAD)
          --profile <name>  an agent profile (Agents screen): its agent, model, budget, reviewer, instruction and skills; --model,
                            --budget and --review-* still win, and --agent replaces both its agent and its model. Default: the
                            project's profile ("profile" in projects.json). A later round keeps the profile of the round it continues;
                            "none" starts it without one
          --agent <name>    claude-code or cursor (default: the project's agent, else claude-code)
          --model <name>    model, e.g. haiku, sonnet, opus; composer-2.5 for cursor (default: the agent's default)
          --budget <usd>    spending limit per run (default: the project's budget_usd, else 0; Cursor reports no cost, see --time-limit)
          --time-limit <min>  longest the agent may work, 0 = no limit (default: 20 for cursor, none for claude-code)
          --allow <tool>    extra tool the agent may use without asking, e.g. "Bash(dotnet test:*)"; repeatable
          --review-agent <name>  the reviewer's agent (default: the project's review_agent, else claude-code)
          --review-model <name>  the reviewer's model, or "off" (default: the project's review_model,
                            else a different model than the author's)

        Sending work back (one ticket):
          --continue <run-id>  continue that run's work on the same branch and worktree (next round)
          --note <text>        the owner's note for the agent
          --resume             the run was paused by a limit (time, budget): go on where it stopped, in the same
                               round and the agent's own session, instead of starting a new round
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
string? previousProfile = null;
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
    previousProfile = previous.Profile;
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
        Round = sameBranch.Max(r => r.Round) + (options.Resume ? 0 : 1), // resuming a paused run is the same round
        Resume = options.Resume,
        SessionId = options.Resume ? previous.SessionId : null,
        Note = options.Note,
        MergeBaseBranch = options.MergeBase,
        PushWhenDone = sameBranch.Any(r => r.PullRequestNumber is not null),
        PreviousCheck = previous.Check,
        PreviousReview = previous.Review,
        EarlierReviews = [.. sameBranch.OrderBy(r => r.StartedAt).Select(r => r.Review).OfType<ReviewFinished>().Where(r => r.Error is null)],
        PreviousCommit = previous.Commit,
        DismissedFindings = [.. sameBranch.SelectMany(r => r.DismissedFindings).Distinct()],
    };
}

var config = await GalleyConfig.LoadAsync(GalleyPaths.Config);
var projectPath = resume?.Workspace.RepositoryRoot ?? options.WorkingDirectory;
var project = config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, projectPath));

// A profile that was asked for must exist; one a later round only inherits may have been deleted since.
// A first round without --profile gets the project's default profile; a later round keeps its own.
var projectProfile = options.ContinueRunId is null ? project?.Profile : null;
var profile = config.FindProfile(options.Profile ?? previousProfile ?? projectProfile);
if (profile is null && options.Profile is { } wanted && wanted != AgentProfile.None)
{
    Console.Error.WriteLine($"error: there is no agent profile '{wanted}'{(config.Profiles.Count > 0 ? $" (profiles: {string.Join(", ", config.Profiles.Select(p => p.Name))})" : "")}");
    return 2;
}

if (profile is null && options.Profile is null && previousProfile is null && projectProfile is not null)
{
    Console.Error.WriteLine($"note: the project's default profile '{projectProfile}' is gone; the run goes without a profile.");
}

if (profile is null && options.Profile is null && previousProfile is not null)
{
    Console.Error.WriteLine($"note: the profile '{previousProfile}' of the earlier round is gone; this round goes on without it.");
}

// A skill that is gone does not stop the work; the log records the ones the agent really got.
var (skills, missingSkills) = Galley.Core.Skills.SkillLibrary.Pick(Galley.Core.Skills.SkillLibrary.Load(GalleyPaths.Home), profile?.Skills ?? []);
if (missingSkills.Count > 0)
{
    Console.Error.WriteLine($"note: the run goes without skills the profile '{profile!.Name}' names but the skills folder does not have (or cannot use): {string.Join(", ", missingSkills)}");
}

// A later round keeps the agent of the round it continues, unless told otherwise.
var agent = options.Agent ?? (options.Profile is null ? previousAgent : null) ?? profile?.Agent ?? previousAgent ?? project?.Agent ?? AgentNames.ClaudeCode;
if (resume is { SessionId: not null } && agent != previousAgent)
{
    resume = resume with { SessionId = null }; // another agent cannot go on in this one's session
}

var reviewAgent = options.ReviewAgent ?? profile?.ReviewAgent ?? project?.ReviewAgent ?? AgentNames.ClaudeCode;
foreach (var name in (string[])[agent, reviewAgent])
{
    if (!AgentNames.All.Contains(name))
    {
        Console.Error.WriteLine($"error: unknown agent '{name}' (known: {string.Join(", ", AgentNames.All)})");
        return 2;
    }
}

// With --agent given, no --model means that agent's default: the app passes exactly what stands in its fields.
var model = options.Model ?? (options.Agent is null ? profile?.ModelFor(agent) : null);

IAgentAdapter Adapter(string name) => AgentFactory.Create(name, config, options.ExtraTools);

// The daily budget: going over it is the owner's decision, so no run starts past it, whoever asked for the run.
var reviewerModel = IntentReview.ReviewerModel(model, options.ReviewModel ?? profile?.ReviewModel ?? project?.ReviewModel, reviewAgent);
// One start at a time: held from this check until the runs are in the log, so a second start sees what this one took.
// Never held for long: it is let go when every run has started, and after two minutes whatever happens.
using var startLock = await StartLock.AcquireAsync(GalleyPaths.Home, TimeSpan.FromSeconds(60));
_ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => startLock?.Dispose(), TaskScheduler.Default);
var notStarted = tickets.Count;
var today = await Galley.Core.Assistant.GalleyState.LoadAsync(eventLog, GalleyPaths.Config);
// Limits are the owner's, set once: --budget, else the project's budget_usd, else none ("0").
(decimal? runBudget, var openBudget) = (options.BudgetUsd ?? profile?.BudgetUsd ?? project?.BudgetUsd ?? config.RunBudgetUsd, false);
if (runBudget is not > 0)
{
    // No amount of its own: the run may use what is left of the day, and does not hold it back from other runs.
    // Without a daily budget either, nothing limits it.
    (runBudget, openBudget) = (today.LeftToday(DateTimeOffset.Now), true);
    if (runBudget is { } rest && tickets.Count > 1)
    {
        runBudget = Math.Floor(rest / tickets.Count * 100) / 100; // started together, they share it: each alone would be given all of it
    }

    if (runBudget is < 0.05m)
    {
        return await HoldRunsAsync("Nothing is left of today's budget; raise the daily budget (Usage screen in the app, or daily_budget_usd in projects.json).", 0, open: true);
    }

    if (runBudget is null && (AgentNames.ReportsCost(agent) || reviewerModel is not null && AgentNames.ReportsCost(reviewAgent)))
    {
        Console.Error.WriteLine("note: no budget limit for this run (no budget for the run and no daily budget are set).");
    }
}

if (today.BudgetWarning(DateTimeOffset.Now) is { } little)
{
    Console.Error.WriteLine($"note: {little}");
}

var plannedUsd = openBudget ? 0 : DailyBudget.Planned(runBudget, agent, reviewerModel is null ? null : reviewAgent) * tickets.Count;
if (today.BudgetRefusal(plannedUsd, DateTimeOffset.Now) is { } overBudget)
{
    return await HoldRunsAsync(overBudget, plannedUsd / tickets.Count, open: false);
}

// Today's budget does not cover the runs: they are not lost, they wait in the app for the owner's "Resume paused".
// A paused run that is being resumed stays paused, so it is only refused.
Task<int> HoldRunsAsync(string reason, decimal plannedEach, bool open) => HeldCommand.HoldOrRefuseAsync(
    eventLog, config, projectPath, reason,
    options.Resume ? [] : tickets.Select((ticket, i) => new HeldCommand.Work(
        resume is null ? "run" : "round", ticket.Id, resume is null ? ticket.Id : $"{ticket.Id} round {resume.Round}",
        ["run", Path.GetFullPath(options.TicketPaths[i]), "--cwd", options.WorkingDirectory, .. options.Options], plannedEach, open)).ToList());

var timeLimitMinutes = options.TimeLimitMinutes ?? project?.TimeLimitMinutes ?? (config.TimeLimitMinutes > 0 ? config.TimeLimitMinutes : AgentNames.DefaultTimeLimitMinutes(agent));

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

// A new run starts from the project's base branch as it is on GitHub now, not from what is checked out in the folder.
var startFrom = options.BaseRef;
if (startFrom is null && resume is null)
{
    try
    {
        startFrom = await Galley.Core.Git.ProjectBase.RemoteRefAsync(options.WorkingDirectory, project?.BaseBranch);
    }
    catch (Galley.Core.Git.GitException e)
    {
        Console.Error.WriteLine($"error: {e.Message}");
        return 2;
    }

    if (startFrom is not null && await Galley.Core.Git.ProjectBase.UnpushedAsync(options.WorkingDirectory, startFrom) is > 0 and var unpushed)
    {
        Console.Error.WriteLine($"note: the project folder has {unpushed} commit(s) that {startFrom} does not have; the run starts from {startFrom}, without them.");
    }
}

var settings = new RunSettings
{
    WorkingDirectory = options.WorkingDirectory,
    BaseRef = startFrom,
    Branch = options.Branch,
    BranchPattern = project?.BranchPattern,
    Model = model,
    Profile = profile,
    Skills = skills,
    MaxBudgetUsd = runBudget,
    OpenBudget = openBudget,
    Continue = resume,
    Check = project?.Check,
    Setup = project?.Setup,
    Protected = project?.Protected ?? [],
    ReviewModel = reviewerModel,
    TimeLimit = timeLimitMinutes is > 0 and var minutes ? TimeSpan.FromMinutes(minutes) : null, // 0 = no time limit
};

// The owner lowers the day's budget while runs are going on: a run it no longer covers pauses, as it would have
// waited had it been started now. Only a lower budget is looked at, so a raise or other settings never pause a run.
Func<CancellationToken, Task<string?>>? LoweredBudgetCheck()
{
    if (!AgentNames.ReportsCost(agent))
    {
        return null;
    }

    var seen = config.DailyBudgetUsd; // each run keeps its own, so every run going on notices the change
    return async cancellationToken =>
    {
        var daily = (await GalleyConfig.LoadAsync(GalleyPaths.Config, cancellationToken)).DailyBudgetUsd;
        var lowered = daily > 0 && (seen <= 0 || daily < seen);
        seen = daily;
        return lowered
            ? (await Galley.Core.Assistant.GalleyState.LoadAsync(eventLog, GalleyPaths.Config)).NoLongerCovers(openBudget, runBudget, DateTimeOffset.Now)
            : null;
    };
}

var output = new object();
var showPrefix = tickets.Count > 1;

async Task<RunOutcome> RunOneAsync(Ticket ticket)
{
    var outcome = RunOutcome.Failed;
    var prefix = showPrefix ? $"[{ticket.Id}] " : "";
    await foreach (var stored in coordinator.RunAsync(ticket, settings with { PauseCheck = LoweredBudgetCheck() }, stop.Token))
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

        // In the log now, with what it holds of the budget: the next start may look.
        if (stored.Event is RunStarted && Interlocked.Decrement(ref notStarted) <= 0)
        {
            startLock?.Dispose();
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
    decimal? BudgetUsd,
    IReadOnlyList<string> ExtraTools,
    string? ContinueRunId,
    string? Note,
    bool MergeBase,
    string? ReviewModel,
    string? Agent,
    string? ReviewAgent,
    int? TimeLimitMinutes,
    string? Branch = null,
    bool Resume = false,
    string? Profile = null)
{
    /// <summary>The options as given, without the tickets and --cwd: what a held run is started with later.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    public static RunArguments Parse(string[] args)
    {
        string? branch = null, profile = null;
        string? model = null, baseRef = null, continueRunId = null, note = null, reviewModel = null, agent = null, reviewAgent = null;
        int? timeLimit = null;
        var mergeBase = false;
        var resumePaused = false;
        var tickets = new List<string>();
        var workingDirectory = Directory.GetCurrentDirectory();
        decimal? budget = null;
        var tools = new List<string>();
        var given = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            var first = i;

            switch (args[i])
            {
                case "--cwd": workingDirectory = Path.GetFullPath(Value()); break;
                case "--base": baseRef = Value(); break;
                case "--branch": branch = Value(); break;
                case "--model": model = Value(); break;
                case "--budget":
                    var amount = Value();
                    budget = Galley.Core.Runs.Usd.TryParse(amount, out var b) ? b
                        : decimal.TryParse(amount.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var zero) && zero == 0 ? 0
                        : throw new ArgumentException("--budget must be a positive number, e.g. 0.50, or 0 for what is left of today's budget");
                    break;
                case "--allow": tools.Add(Value()); break;
                case "--continue": continueRunId = Value(); break;
                case "--note": note = Value(); break;
                case "--merge-base": mergeBase = true; break;
                case "--resume": resumePaused = true; break;
                case "--review-model": reviewModel = Value(); break;
                case "--agent": agent = Value(); break;
                case "--profile": profile = Value(); break;
                case "--review-agent": reviewAgent = Value(); break;
                case "--time-limit":
                    timeLimit = int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var t)
                        ? t
                        : throw new ArgumentException("--time-limit must be a whole number of minutes, e.g. 20 (0 = no time limit)");
                    break;
                case var arg when arg.StartsWith("--", StringComparison.Ordinal): throw new ArgumentException($"unknown option {arg}");
                case var arg: tickets.Add(arg); break;
            }

            if (args[first] != "--cwd" && args[first].StartsWith("--", StringComparison.Ordinal))
            {
                given.AddRange(args[first..(i + 1)]);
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

        if (branch is not null && (tickets.Count > 1 || continueRunId is not null))
        {
            throw new ArgumentException("--branch names the branch of one new run: give one ticket, and not with --continue");
        }

        return new RunArguments(tickets, workingDirectory, baseRef, model, budget, tools, continueRunId, note, mergeBase, reviewModel, agent, reviewAgent, timeLimit, branch,
            resumePaused && continueRunId is null ? throw new ArgumentException("--resume needs --continue <run-id>") : resumePaused, profile) { Options = given };
    }
}
