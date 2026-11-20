using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>One row in the run list.</summary>
public sealed class RunItemViewModel(RunSummary summary) : ObservableObject
{
    public RunSummary Summary { get; private set; } = summary;

    public string RunId => Summary.RunId;
    public string TicketId => Summary.TicketId;
    public string TicketTitle => Summary.TicketTitle;
    public string WorkingDirectory => Summary.WorkingDirectory;
    public string? Error => Summary.Error;

    public string AgentLine => $"{Summary.Agent}{(Summary.Model is null ? "" : $" · {Summary.Model}")}";
    public string StatusText => Summary.Status.ToString().ToLowerInvariant();
    public bool IsRunning => Summary.Status == RunStatus.Running;
    public bool IsCompleted => Summary.Status == RunStatus.Completed;
    public bool IsFailed => Summary.Status == RunStatus.Failed;
    public bool IsStopped => Summary.Status == RunStatus.Stopped;

    public string Started => Summary.StartedAt.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.InvariantCulture);
    public string Duration => Format((Summary.FinishedAt ?? DateTimeOffset.UtcNow) - Summary.StartedAt);
    public string Cost => Summary.CostUsd is { } c ? "$" + c.ToString("0.000", CultureInfo.InvariantCulture) : "–";
    public string Activity => $"{Summary.ToolCalls} tool calls{(Summary.Turns > 0 ? $" · {Summary.Turns} turns" : "")}";

    public void Update(RunSummary summary)
    {
        Summary = summary;
        OnPropertyChanged(string.Empty); // every derived property may have changed
    }

    /// <summary>Running runs show a ticking duration.</summary>
    public void Tick()
    {
        if (IsRunning)
        {
            OnPropertyChanged(nameof(Duration));
        }
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
}
