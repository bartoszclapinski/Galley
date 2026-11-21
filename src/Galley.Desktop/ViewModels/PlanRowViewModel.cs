using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>A row in a project's plan: either a group header or a ticket.</summary>
public sealed class PlanRowViewModel : ObservableObject
{
    private PlanRowViewModel(string key, string? header, PlanItem? item, string projectName)
    {
        Key = key;
        Header = header;
        Item = item;
        ProjectName = projectName;
    }

    public static PlanRowViewModel ForHeader(string header, int count) =>
        new("header:" + header, $"{header.ToUpperInvariant()} · {count}", null, "");

    public static PlanRowViewModel ForTicket(PlanItem item, string projectName) =>
        new("ticket:" + item.TicketId, null, item, projectName);

    public string Key { get; }
    public string? Header { get; private set; }
    public PlanItem? Item { get; private set; }
    public string ProjectName { get; }

    public bool IsHeader => Item is null;
    public bool IsTicket => Item is not null;

    public string TicketId => Item?.TicketId ?? "";
    public string Title => Item?.Title ?? "";

    public string StateText => Item?.State switch
    {
        TicketState.NeedsYou => "needs you",
        TicketState.InReview => Item.PullRequestNumber is { } n ? $"PR #{n}" : "PR open",
        { } state => state.ToString().ToLowerInvariant(),
        null => "",
    };

    public bool IsNeedsYou => Item?.State == TicketState.NeedsYou;
    public bool IsInReview => Item?.State == TicketState.InReview;
    public bool IsDone => Item?.State == TicketState.Done;
    public bool IsDropped => Item?.State == TicketState.Dropped;
    public bool IsRunning => Item?.State == TicketState.Running;
    public bool IsPlanned => Item?.State == TicketState.Planned;
    public bool IsFailed => Item?.State is TicketState.Failed;
    public bool IsStopped => Item?.State is TicketState.Stopped;
    public bool IsAbandoned => Item?.State is TicketState.Abandoned;

    public string Cost => Item is { RunCount: > 0 } i ? "$" + i.TotalCostUsd.ToString("0.000", CultureInfo.InvariantCulture) : "";
    public string Runs => Item is { RunCount: > 0 } i ? $"{i.RunCount} run{(i.RunCount == 1 ? "" : "s")}" : "";
    public string Branch => Item?.LatestRun?.Branch ?? "";
    public string Round => Item?.LatestRun is { Round: > 1 } run ? $"round {run.Round}" : "";

    /// <summary>When the latest run started, or "not run yet".</summary>
    public string When => Item?.LatestRun is { } run
        ? run.StartedAt.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.InvariantCulture)
        : IsTicket ? "not run yet" : "";

    /// <summary>"⚠ T-004" when merging both would conflict, "≈ T-004" when they only change the same files.</summary>
    public string OverlapText { get; private set; } = "";

    public bool HasOverlap => OverlapText.Length > 0;
    public bool OverlapConflicts { get; private set; }

    public void SetOverlap(string text, bool conflicts)
    {
        if (text == OverlapText && conflicts == OverlapConflicts)
        {
            return;
        }

        (OverlapText, OverlapConflicts) = (text, conflicts);
        OnPropertyChanged(nameof(OverlapText));
        OnPropertyChanged(nameof(HasOverlap));
        OnPropertyChanged(nameof(OverlapConflicts));
    }

    public void Update(string? header, PlanItem? item)
    {
        Header = header;
        Item = item;
        OnPropertyChanged(string.Empty);
    }
}
