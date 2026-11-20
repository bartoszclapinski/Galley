using System.Diagnostics;
using System.Globalization;

namespace Galley.Desktop.Services;

/// <summary>What to run: one ticket file in one project, with run settings.</summary>
public sealed record LaunchRequest
{
    public required string TicketPath { get; init; }
    public required string ProjectPath { get; init; }
    public string? Model { get; init; }
    public required decimal BudgetUsd { get; init; }
    public IReadOnlyList<string> Allow { get; init; } = [];
}

/// <summary>Starts runs. The app never runs agents itself: it starts a <c>galley run</c> process.</summary>
public interface IRunLauncher
{
    /// <summary>
    /// Starts the run in the background and returns at once. If the process fails before it can
    /// record anything (e.g. bad arguments), <paramref name="onEarlyExit"/> gets the reason.
    /// </summary>
    void Start(LaunchRequest request, Action<string> onEarlyExit);
}

/// <summary>
/// Starts <c>galley run</c> as a separate process, so a run survives closing the app and there is
/// one way of running agents: the same as in the terminal. Progress comes back through the event log.
/// </summary>
public sealed class ProcessRunLauncher : IRunLauncher
{
    public void Start(LaunchRequest request, Action<string> onEarlyExit)
    {
        var (fileName, prefix) = LocateCli();
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = request.ProjectPath,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in prefix.Concat(BuildArguments(request)))
        {
            info.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.Exited += (_, _) =>
        {
            // Exit code 2 = galley could not start the run (bad arguments, unreadable ticket); nothing reached the log.
            if (process.ExitCode == 2)
            {
                onEarlyExit($"galley run could not start {Path.GetFileName(request.TicketPath)} (exit code 2). Try the same command in a terminal to see why.");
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

        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            args.AddRange(["--model", request.Model.Trim()]);
        }

        foreach (var tool in request.Allow)
        {
            args.AddRange(["--allow", tool]);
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
