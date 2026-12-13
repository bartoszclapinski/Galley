using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Projects;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Desktop.ViewModels;

/// <summary>A project in the navigation and its plan.</summary>
public sealed class ProjectViewModel(string path, ProjectConfig? config) : ObservableObject
{
    private static readonly (string Title, TicketState[] States)[] Groups =
    [
        ("Needs me", [TicketState.NeedsYou, TicketState.InReview]),
        ("Running", [TicketState.Running]),
        ("Failed or stopped", [TicketState.Failed, TicketState.Stopped, TicketState.Abandoned]),
        ("Done", [TicketState.Done, TicketState.Dropped]),
        ("Planned", [TicketState.Planned]),
    ];

    public string Path { get; } = path;
    public ProjectConfig? Config { get; private set; } = config;

    /// <summary>Registered in projects.json; otherwise known only from runs in the log.</summary>
    public bool IsRegistered => Config is not null;

    public string Name => Config?.DisplayName ?? System.IO.Path.GetFileName(Path);
    public string Subtitle => IsRegistered ? Summary : "not added · " + Summary;

    public ObservableCollection<PlanRowViewModel> Rows { get; } = [];
    public IReadOnlyList<PlanItem> Items { get; private set; } = [];
    public IReadOnlyList<TicketFile> TicketFiles { get; set; } = [];

    public int Running => Items.Count(i => i.State == TicketState.Running);
    /// <summary>Tickets waiting for a decision (a review or a pull request).</summary>
    public int TicketsNeedingYou => Items.Count(i => i.State is TicketState.NeedsYou or TicketState.InReview);

    /// <summary>Retro proposals and Assistant requests waiting for the owner.</summary>
    public int WaitingCount { get; private set; }

    /// <summary>Everything in NEEDS ME (prototype: questions, results, proposals).</summary>
    public int NeedsYou => TicketsNeedingYou + WaitingCount;
    public int Done => Items.Count(i => i.State == TicketState.Done);
    public int Planned => Items.Count(i => i.State == TicketState.Planned);
    public int Failed => Items.Count(i => i.State is TicketState.Failed or TicketState.Stopped or TicketState.Abandoned);
    public bool HasNeedsYou => NeedsYou > 0;

    public decimal CostTodayUsd { get; private set; }
    public string CostToday => "$" + CostTodayUsd.ToString("0.00", CultureInfo.InvariantCulture) + " today";

    public string Summary => $"{Running} running · {NeedsYou} need you · {Planned} planned";

    public int BrokenTicketFiles => TicketFiles.Count(f => f.Ticket is null);

    /// <summary>A new project: no tickets and no map yet. The Assistant reads what is in the folder and plans the first tickets.</summary>
    public bool CanStartProject => IsRegistered && Items.Count == 0 && TicketFiles.Count == 0 && !ProjectMap.Exists(Path);

    /// <summary>Shown when there is nothing to plan yet.</summary>
    public string? Hint => Items.Count > 0 ? null
        : CanStartProject ? $"No tickets yet. Start project asks the Assistant to read the folder and plan the first tickets (they are Markdown files in {TicketStore.Directory(Path)})."
        : IsRegistered ? $"No tickets yet. Add Markdown tickets to {TicketStore.Directory(Path)}"
        : "This repository is not added as a project; only its past runs are shown.";

    public string? BrokenFilesText => BrokenTicketFiles > 0
        ? $"{BrokenTicketFiles} ticket file(s) could not be read: " + string.Join("; ", TicketFiles.Where(f => f.Ticket is null).Select(f => $"{System.IO.Path.GetFileName(f.Path)}: {f.Error}"))
        : null;

    // ── The project card on "All projects" (prototype: Projects screen) ──────

    /// <summary>Where the project lives, shortened: its parent folder and its own.</summary>
    public string Location
    {
        get
        {
            var full = System.IO.Path.TrimEndingDirectorySeparator(Path);
            var parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(full) ?? "");
            return parent.Length == 0 ? full : $"{parent} / {System.IO.Path.GetFileName(full)}";
        }
    }

    public string StatusLabel => NeedsYou > 0 ? $"{NeedsYou} need you" : Running > 0 ? "running" : IsRegistered ? "idle" : "not added";
    public bool StatusNeedsYou => NeedsYou > 0;
    public bool StatusRunning => NeedsYou == 0 && Running > 0;
    public bool IsIdle => Running == 0;

    /// <summary>Agents at work now, e.g. "claude-code · haiku".</summary>
    public IReadOnlyList<string> AgentChips => Items
        .Where(i => i.State == TicketState.Running && i.LatestRun is not null)
        .Select(i => i.LatestRun!.Agent + (i.LatestRun.RequestedModel is { } m ? " · " + m : ""))
        .Distinct()
        .ToList();

    public int DoneToday { get; private set; }

    /// <summary>What is going on: running tickets first, then those waiting for the owner (at most three).</summary>
    public IReadOnlyList<CardLineViewModel> NowLines { get; private set; } = [];

    public string LastActivity { get; private set; } = "";

    /// <summary>Today's spend as a share of the daily budget (0 to 1).</summary>
    public double SpendFraction { get; private set; }

    /// <summary>"2 working · 3 need you · $1.20 today" in the Runs header.</summary>
    public string HeaderStats => $"{Running} working · {NeedsYou} need you · {CostToday}";

    public void SetCard(DateTimeOffset now, decimal dailyBudgetUsd)
    {
        // The branch graph (prototype: "branch from main … now"): branches fork off in the order they started,
        // spread along the base; a running branch reaches "now", a finished one shows how long it took.
        var laned = Rows.Where(r => r.IsTableRow && r.Item?.LatestRun is not null).OrderBy(r => r.Item!.LatestRun!.StartedAt).ToList();
        var longest = laned.Select(r => r.Item!.LatestRun!).Where(run => run.FinishedAt is not null).Select(run => (run.FinishedAt!.Value - run.StartedAt).TotalSeconds).DefaultIfEmpty(1).Max();
        for (var i = 0; i < laned.Count; i++)
        {
            var laneRun = laned[i].Item!.LatestRun!;
            var fork = 0.04 + 0.62 * (laned.Count == 1 ? 0 : (double)i / (laned.Count - 1));
            var head = laneRun.FinishedAt is { } end
                ? Math.Min(0.97, fork + 0.08 + 0.25 * Math.Clamp((end - laneRun.StartedAt).TotalSeconds / Math.Max(1, longest), 0, 1))
                : 1;
            laned[i].SetLanePosition(fork, head);
        }

        var suggestion = (Config?.Agent ?? Galley.Core.Agents.AgentNames.ClaudeCode) + (Config?.Model is { } model ? " · " + model : "");
        foreach (var row in Rows.Where(r => r.IsTicket))
        {
            row.Suggestion = suggestion;
        }

        var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime);
        DoneToday = Items.Count(i => i.State == TicketState.Done && i.Decision is { } d && DateOnly.FromDateTime(d.OccurredAt.ToLocalTime().DateTime) == today);
        NowLines = Items
            .Where(i => i.State is TicketState.Running or TicketState.NeedsYou or TicketState.InReview)
            .OrderBy(i => i.State == TicketState.Running ? 0 : 1)
            .ThenByDescending(i => i.LatestRun?.LastEventAt)
            .Take(3)
            .Select(i => CardLineViewModel.Of(i, now))
            .ToList();
        var latest = Items.Where(i => i.LatestRun is not null).MaxBy(i => i.LatestRun!.LastEventAt);
        LastActivity = latest?.LatestRun is { } run ? $"{Ago(now - run.LastEventAt)} ago: {latest.TicketId} {What(latest)}" : "";
        SpendFraction = dailyBudgetUsd <= 0 ? 0 : (double)Math.Clamp(CostTodayUsd / dailyBudgetUsd, 0, 1);
        OnPropertyChanged(string.Empty);
    }

    private static string What(PlanItem item) => item.State switch
    {
        TicketState.Running => "is running",
        TicketState.NeedsYou => "finished, waits for you",
        TicketState.InReview => "has a pull request",
        TicketState.Done => "was merged",
        TicketState.Dropped => "was dropped",
        TicketState.Failed => "failed",
        TicketState.Stopped => item.LatestRun?.PausedBy is null ? "was stopped" : "is paused by a limit",
        _ => item.State.ToString().ToLowerInvariant(),
    };

    internal static string Ago(TimeSpan span) => span.TotalMinutes < 1 ? "just now"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours}h"
        : $"{(int)span.TotalDays}d";

    public void SetConfig(ProjectConfig? config)
    {
        Config = config;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Rebuilds the plan, reusing row objects so the selection survives refreshes.</summary>
    /// <param name="waiting">Retro proposals and Assistant requests: they open the NEEDS ME group.</param>
    public void SetPlan(IReadOnlyList<PlanItem> items, decimal costTodayUsd, IReadOnlyList<PlanRowViewModel>? waiting = null)
    {
        Items = items;
        CostTodayUsd = costTodayUsd;
        waiting ??= [];
        WaitingCount = waiting.Count;

        var wanted = new List<(string Key, string? Header, PlanItem? Item)>();
        foreach (var (title, states) in Groups)
        {
            var group = items.Where(i => states.Contains(i.State)).ToList();
            var extra = states.Contains(TicketState.NeedsYou) ? waiting : [];
            if (group.Count + extra.Count == 0)
            {
                continue;
            }

            wanted.Add(("header:" + title, $"{title.ToUpperInvariant()} · {group.Count + extra.Count}", null));
            wanted.AddRange(extra.Select(w => (w.Key, (string?)null, (PlanItem?)null)));
            var ordered = states.Contains(TicketState.Planned)
                ? group.OrderBy(i => i.TicketId, StringComparer.OrdinalIgnoreCase)
                : states.Contains(TicketState.Done)
                    ? group.OrderByDescending(i => i.Decision?.OccurredAt)
                    : group.OrderByDescending(i => i.LatestRun?.StartedAt);
            wanted.AddRange(ordered.Select(i => ("ticket:" + i.TicketId, (string?)null, (PlanItem?)i)));
        }

        // The same rows in the same order: they are updated in place. Rebuilding the list would recreate every row
        // on screen each refresh, and an open menu or list in a row would close under the owner's hand.
        var fresh = waiting.ToDictionary(w => w.Key);
        if (wanted.Select(w => w.Key).SequenceEqual(Rows.Select(r => r.Key)))
        {
            for (var i = 0; i < wanted.Count; i++)
            {
                if (fresh.TryGetValue(wanted[i].Key, out var waitingRow))
                {
                    if (Equals(Rows[i].Proposal, waitingRow.Proposal) && Equals(Rows[i].Request, waitingRow.Request) && Equals(Rows[i].PlanProposal, waitingRow.PlanProposal))
                    {
                        continue; // unchanged: keep the row (and its expanded panel) as it is
                    }

                    waitingRow.SetExpanded(Rows[i].IsExpanded);
                    Rows[i] = waitingRow; // a proposal or request carries its own data: take the new one
                }
                else
                {
                    Rows[i].Update(wanted[i].Header, wanted[i].Item);
                }
            }
        }
        else
        {
            var existing = Rows.ToDictionary(r => r.Key);
            Rows.Clear();
            foreach (var (key, header, item) in wanted)
            {
                if (fresh.TryGetValue(key, out var waitingRow))
                {
                    Rows.Add(waitingRow);
                    continue;
                }

                if (existing.TryGetValue(key, out var row))
                {
                    row.Update(header, item);
                }
                else
                {
                    row = item is null ? PlanRowViewModel.ForHeader(key, header!) : PlanRowViewModel.ForTicket(item, Name);
                    row.Update(header, item);
                }

                Rows.Add(row);
            }
        }

        ApplyGroups();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Groups the owner collapsed (by header key): remembered while the app runs.</summary>
    private readonly HashSet<string> _collapsed = [];

    /// <summary>Collapses a group to its header, or opens it again.</summary>
    public void ToggleGroup(PlanRowViewModel header)
    {
        if (header.IsHeader && !_collapsed.Remove(header.Key))
        {
            _collapsed.Add(header.Key);
        }

        ApplyGroups();
    }

    private void ApplyGroups()
    {
        var collapsed = false;
        foreach (var row in Rows)
        {
            if (row.IsHeader)
            {
                collapsed = _collapsed.Contains(row.Key);
            }

            row.SetGroup(collapsed);
        }
    }
}

/// <summary>One line on a project card: a ticket, who works on it, its state and time.</summary>
public sealed record CardLineViewModel(string TicketId, string Agent, string Label, bool IsRunning, string Time)
{
    public bool IsWaiting => !IsRunning;

    public static CardLineViewModel Of(PlanItem item, DateTimeOffset now)
    {
        var run = item.LatestRun;
        var running = item.State == TicketState.Running;
        var label = item.State switch
        {
            TicketState.Running => "running",
            TicketState.InReview => item.PullRequestNumber is { } n ? $"PR #{n}" : "pull request",
            _ => "needs you",
        };
        var time = run is null ? ""
            : running ? Clock(now - run.StartedAt)
            : run.FinishedAt is { } f ? f.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "";
        return new CardLineViewModel(item.TicketId, run?.Agent ?? "", label, running, time);
    }

    internal static string Clock(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";
}
