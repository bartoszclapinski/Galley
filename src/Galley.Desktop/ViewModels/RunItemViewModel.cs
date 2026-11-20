using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>One row in the run list.</summary>
public sealed class RunItemViewModel(RunSummary summary, Func<RunSummary, bool>? isHostAlive = null) : ObservableObject
{
    private readonly Func<RunSummary, bool> _isHostAlive = isHostAlive ?? HostProcess.IsAlive;

    public RunSummary Summary { get; private set; } = summary;

    public string RunId => Summary.RunId;
    public string TicketId => Summary.TicketId;
    public string TicketTitle => Summary.TicketTitle;
    public string WorkingDirectory => Summary.WorkingDirectory;
    public string? Error => Summary.Error;

    public string AgentLine => $"{Summary.Agent}{(Summary.Model is null ? "" : $" · {Summary.Model}")}";
    /// <summary>Still "running" in the log, but the Galley process that ran it is gone (crash, kill, reboot).</summary>
    public bool IsAbandoned => Summary.Status == RunStatus.Running && !_isHostAlive(Summary);

    public string StatusText => IsAbandoned ? "abandoned" : Summary.Status.ToString().ToLowerInvariant();
    public bool IsRunning => Summary.Status == RunStatus.Running && !IsAbandoned;
    public bool IsCompleted => Summary.Status == RunStatus.Completed;
    public bool IsFailed => Summary.Status == RunStatus.Failed;
    public bool IsStopped => Summary.Status == RunStatus.Stopped;

    public string Started => Summary.StartedAt.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.InvariantCulture);
    /// <summary>Until now while running; until the last event for a finished or abandoned run.</summary>
    public string Duration => Format(
        (Summary.FinishedAt ?? (IsAbandoned ? Summary.LastEventAt : DateTimeOffset.UtcNow)) - Summary.StartedAt);
    public string Cost => Summary.CostUsd is { } c ? "$" + c.ToString("0.000", CultureInfo.InvariantCulture) : "–";
    public string Branch => Summary.Branch ?? "no branch";
    public string Location => Summary.WorktreePath ?? Summary.WorkingDirectory;
    public bool HasCommit => Summary.Commit is not null;
    public string Changes => Summary.Commit is { } c
        ? $"committed {c[..Math.Min(8, c.Length)]}: {Summary.FilesChanged} files, +{Summary.Insertions} −{Summary.Deletions}"
        : Summary.Status == RunStatus.Running ? "" : "no changes committed";

    public string Activity => $"{Summary.ToolCalls} tool calls{(Summary.Turns > 0 ? $" · {Summary.Turns} turns" : "")}";

    public void Update(RunSummary summary)
    {
        Summary = summary;
        OnPropertyChanged(string.Empty); // every derived property may have changed
    }

    /// <summary>Running runs show a ticking duration.</summary>
    public void Tick()
    {
        if (Summary.Status == RunStatus.Running)
        {
            OnPropertyChanged(string.Empty); // duration ticks; the host may also have died meanwhile
        }
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
}

/// <summary>Checks whether the Galley process that started a run is still alive.</summary>
internal static class HostProcess
{
    public static bool IsAlive(RunSummary run)
    {
        if (run.HostProcessId is not { } pid)
        {
            return true; // older runs did not record their host; do not guess
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            // A process started after the run cannot be its host: the id was reused.
            return !process.HasExited && process.StartTime.ToUniversalTime() <= run.StartedAt.UtcDateTime.AddSeconds(1);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
