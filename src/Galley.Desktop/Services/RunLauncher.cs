using System.Diagnostics;
using System.Globalization;

namespace Galley.Desktop.Services;

/// <summary>What to run: one ticket file in one project, with run settings.</summary>
public sealed record LaunchRequest
{
    public required string TicketPath { get; init; }
    public required string ProjectPath { get; init; }
    /// <summary>"claude-code" or "cursor"; null = galley run decides (the project's agent).</summary>
    public string? Agent { get; init; }

    public string? Model { get; init; }

    /// <summary>The agent profile by name, or "none"; null = galley run decides (a later round keeps its own).</summary>
    public string? Profile { get; init; }

    public string? ReviewAgent { get; init; }

    /// <summary>The reviewer's model, or "off"; null = galley run decides (project setting, else automatic).</summary>
    public string? ReviewModel { get; init; }

    public required decimal BudgetUsd { get; init; }
    public IReadOnlyList<string> Allow { get; init; } = [];

    /// <summary>Send back: continue this run's work on the same branch.</summary>
    public string? ContinueRunId { get; init; }

    public string? Note { get; init; }

    /// <summary>Merge the latest base branch into the run's branch first (PR conflicts).</summary>
    public bool MergeBase { get; init; }

    /// <summary>The run to continue was paused by a limit: go on where it stopped instead of starting a new round.</summary>
    public bool Resume { get; init; }

    /// <summary>What the run starts from (e.g. "origin/main"); null = what is checked out in the project.</summary>
    public string? BaseRef { get; init; }

    /// <summary>The name the owner gave the ticket's branch; null = named by the project's pattern.</summary>
    public string? Branch { get; init; }
}

/// <summary>Starts runs. The app never runs agents itself: it starts a <c>galley run</c> process.</summary>
public interface IRunLauncher
{
    /// <summary>
    /// Starts the run in the background and returns at once. If the process fails before it can
    /// record anything (e.g. bad arguments), <paramref name="onEarlyExit"/> gets the reason.
    /// </summary>
    void Start(LaunchRequest request, Action<string> onEarlyExit);

    /// <summary>Starts galley with a command line recorded earlier (work that waited for the day's budget).</summary>
    void StartArguments(string projectPath, IReadOnlyList<string> arguments, Action<string> onEarlyExit);

    /// <summary>Starts <c>galley review</c>: a finished run is reviewed again, with a budget of its own.</summary>
    void StartReview(ReviewLaunchRequest request, Action<string> onEarlyExit);

    /// <summary>Starts <c>galley retro</c> for a project in the background, like a run.</summary>
    void StartRetro(RetroLaunchRequest request, Action<string> onEarlyExit);

    /// <summary>Starts <c>galley evaluate</c> for an R ticket in the background.</summary>
    void StartEvaluation(EvaluationLaunchRequest request, Action<string> onEarlyExit);

    /// <summary>Sends a message to the Assistant (<c>galley ask</c>) in the background; the answer comes through the log.</summary>
    void StartAsk(AskLaunchRequest request, Action<string> onEarlyExit);
}

/// <summary>A review of a finished run, done again.</summary>
public sealed record ReviewLaunchRequest
{
    public required string RunId { get; init; }
    public required string ProjectPath { get; init; }
    public required string Agent { get; init; }
    public string? Model { get; init; }
    public required decimal BudgetUsd { get; init; }

    public IReadOnlyList<string> Arguments =>
    [
        "review", RunId, "--agent", Agent,
        .. Model is null ? (string[])[] : ["--model", Model],
        "--budget", BudgetUsd.ToString(CultureInfo.InvariantCulture),
    ];
}

/// <summary>One message to the Assistant.</summary>
public sealed record AskLaunchRequest
{
    public required string ConversationId { get; init; }
    public required string Message { get; init; }
    public string? Model { get; init; }

    /// <summary>The agent the Assistant runs on; null = Claude Code.</summary>
    public string? Agent { get; init; }

    /// <summary>What this answer may spend, in USD; null = no limit per answer.</summary>
    public decimal? BudgetUsd { get; init; }

    /// <summary>The message is in the log already (Galley wrote it itself, to wake the Assistant).</summary>
    public bool Recorded { get; init; }

    public IReadOnlyList<string> Arguments =>
    [
        "ask", "--conversation", ConversationId,
        .. Agent is null ? (string[])[] : ["--agent", Agent],
        .. Model is null ? (string[])[] : ["--model", Model],
        .. BudgetUsd is { } budget ? ["--budget", budget.ToString(System.Globalization.CultureInfo.InvariantCulture)] : (string[])[],
        .. Recorded ? ["--recorded"] : (string[])[],
        "--", Message,
    ];
}

/// <summary>Trying an instructions change (an R ticket) on earlier tickets.</summary>
public sealed record EvaluationLaunchRequest
{
    public required string ProjectPath { get; init; }
    public required string TicketId { get; init; }
    public required int Repeat { get; init; }
    public required decimal BudgetUsd { get; init; }

    public IReadOnlyList<string> Arguments =>
    [
        "evaluate", "--cwd", ProjectPath, "--ticket", TicketId, "--repeat", Repeat.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--budget", BudgetUsd.ToString(System.Globalization.CultureInfo.InvariantCulture),
    ];
}

/// <summary>A retro of one project's recent runs.</summary>
public sealed record RetroLaunchRequest
{
    public required string ProjectPath { get; init; }
    public required string Agent { get; init; }
    public required string Model { get; init; }
    public required decimal BudgetUsd { get; init; }

    public IReadOnlyList<string> Arguments =>
    [
        "retro", "--cwd", ProjectPath, "--agent", Agent, "--model", Model,
        "--budget", BudgetUsd.ToString(System.Globalization.CultureInfo.InvariantCulture),
    ];
}

/// <summary>
/// Starts <c>galley run</c> as a separate process, so a run survives closing the app and there is
/// one way of running agents: the same as in the terminal. Progress comes back through the event log.
/// </summary>
public sealed class ProcessRunLauncher : IRunLauncher
{
    public void Start(LaunchRequest request, Action<string> onEarlyExit) =>
        StartCli(request.ProjectPath, BuildArguments(request),
            code => onEarlyExit(HeldNote(code) ?? $"galley run could not start {Path.GetFileName(request.TicketPath)} (exit code 2). Try the same command in a terminal to see why."));

    public void StartReview(ReviewLaunchRequest request, Action<string> onEarlyExit) =>
        StartCli(request.ProjectPath, request.Arguments,
            code => onEarlyExit(HeldNote(code) ?? $"galley review could not start for {request.RunId} (exit code 2). Try the same command in a terminal to see why."));

    public void StartRetro(RetroLaunchRequest request, Action<string> onEarlyExit) =>
        StartCli(request.ProjectPath, request.Arguments,
            code => onEarlyExit(HeldNote(code) ?? "galley retro could not start (exit code 2). Try the same command in a terminal to see why."));

    public void StartAsk(AskLaunchRequest request, Action<string> onEarlyExit) =>
        StartCli(Environment.CurrentDirectory, request.Arguments,
            code => onEarlyExit(HeldNote(code) ?? "galley ask could not start (exit code 2). Try the same command in a terminal to see why."));

    public void StartEvaluation(EvaluationLaunchRequest request, Action<string> onEarlyExit) =>
        StartCli(request.ProjectPath, request.Arguments,
            code => onEarlyExit(HeldNote(code) ?? $"galley evaluate could not start {request.TicketId} (exit code 2). Try the same command in a terminal to see why."));

    public void StartArguments(string projectPath, IReadOnlyList<string> arguments, Action<string> onEarlyExit) =>
        StartCli(projectPath, arguments,
            code => onEarlyExit(HeldNote(code) ?? $"galley {arguments.FirstOrDefault()} could not start (exit code 2). Try the same command in a terminal to see why."));

    /// <summary>Exit code 3: galley did not start the work because today's budget does not cover it.</summary>
    private static string? HeldNote(int exitCode) => exitCode == 3
        ? "It did not start: today's budget does not cover it. Work that can wait is under Resume paused; otherwise raise the budget on the Usage screen."
        : null;

    private static void StartCli(string workingDirectory, IEnumerable<string> arguments, Action<int> onBadStart)
    {
        var (fileName, prefix) = LocateCli();
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in prefix.Concat(arguments))
        {
            info.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.Exited += (_, _) =>
        {
            // Exit code 2 = galley could not start (bad arguments, unreadable ticket); nothing reached the log.
            // Exit code 3 = it held or refused the work for the day's budget.
            if (process.ExitCode is 2 or 3)
            {
                onBadStart(process.ExitCode);
            }

            process.Dispose();
        };

        process.Start();
    }

    public static IReadOnlyList<string> BuildArguments(LaunchRequest request)
    {
        var args = new List<string>
        {
            "run", request.TicketPath,
            "--cwd", request.ProjectPath,
            "--budget", request.BudgetUsd.ToString(CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrWhiteSpace(request.BaseRef))
        {
            args.AddRange(["--base", request.BaseRef]);
        }

        if (!string.IsNullOrWhiteSpace(request.Branch) && request.ContinueRunId is null)
        {
            args.AddRange(["--branch", request.Branch]);
        }

        if (!string.IsNullOrWhiteSpace(request.Profile))
        {
            args.AddRange(["--profile", request.Profile]);
        }

        if (!string.IsNullOrWhiteSpace(request.Agent))
        {
            args.AddRange(["--agent", request.Agent]);
        }

        if (!string.IsNullOrWhiteSpace(request.ReviewAgent))
        {
            args.AddRange(["--review-agent", request.ReviewAgent]);
        }

        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            args.AddRange(["--model", request.Model.Trim()]);
        }

        if (!string.IsNullOrWhiteSpace(request.ReviewModel))
        {
            args.AddRange(["--review-model", request.ReviewModel.Trim()]);
        }

        foreach (var tool in request.Allow)
        {
            args.AddRange(["--allow", tool]);
        }

        if (request.ContinueRunId is { } previous)
        {
            args.AddRange(["--continue", previous]);
            if (!string.IsNullOrWhiteSpace(request.Note))
            {
                args.AddRange(["--note", request.Note.Trim()]);
            }

            if (request.Resume)
            {
                args.Add("--resume");
            }

            if (request.MergeBase)
            {
                args.Add("--merge-base");
            }
        }

        return args;
    }

    /// <summary>The galley CLI shipped next to the app: its native launcher, or its dll through dotnet.</summary>
    private static (string FileName, string[] Prefix) LocateCli()
    {
        var directory = AppContext.BaseDirectory;
        var exe = Path.Combine(directory, OperatingSystem.IsWindows() ? "galley.exe" : "galley");
        if (File.Exists(exe))
        {
            return (exe, []);
        }

        var dll = Path.Combine(directory, "galley.dll");
        return File.Exists(dll)
            ? ("dotnet", [dll])
            : throw new FileNotFoundException("The galley CLI was not found next to the app.", exe);
    }
}
