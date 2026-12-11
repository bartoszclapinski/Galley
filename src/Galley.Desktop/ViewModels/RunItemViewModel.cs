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

    /// <summary>A stop was requested; the run is committing and finishing.</summary>
    public bool IsStopping => Summary.StopRequested && Summary.Status == RunStatus.Running && !IsAbandoned;

    public string StatusText => IsAbandoned ? "abandoned" : IsStopping ? "stopping" : Summary.Status.ToString().ToLowerInvariant();
    public bool IsRunning => Summary.Status == RunStatus.Running && !IsAbandoned;
    public bool IsCompleted => Summary.Status == RunStatus.Completed;
    public bool IsFailed => Summary.Status == RunStatus.Failed;
    public bool IsStopped => Summary.Status == RunStatus.Stopped;

    public string Started => Summary.StartedAt.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.InvariantCulture);
    /// <summary>Until now while running; until the last event for a finished or abandoned run.</summary>
    public string Duration => Format(
        (Summary.FinishedAt ?? (IsAbandoned ? Summary.LastEventAt : DateTimeOffset.UtcNow)) - Summary.StartedAt);
    /// <summary>
    /// USD when the agent reports it; else tokens (Cursor bills the plan and reports no cost). A run that ended
    /// without reporting its cost shows its whole budget as an estimate, which is what the daily budget counts.
    /// </summary>
    public string Cost => Summary switch
    {
        _ when Summary.EstimatedCostUsd(_isHostAlive) is { } guess => "~$" + guess.ToString("0.000", CultureInfo.InvariantCulture) + " (estimate)",
        _ when Summary.CostUnknown(_isHostAlive) => "cost unknown",
        { CostUsd: { } c } => "$" + c.ToString("0.000", CultureInfo.InvariantCulture),
        { Tokens: > 0 } s => Tokens(s.Tokens),
        _ => "–",
    };

    private static string Tokens(long n) => n >= 1000
        ? (n / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k tokens"
        : n.ToString(CultureInfo.InvariantCulture) + " tokens";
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
