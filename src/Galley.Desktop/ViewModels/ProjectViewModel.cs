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
        ("Needs you", [TicketState.NeedsYou, TicketState.InReview]),
        ("Running", [TicketState.Running]),
        ("Planned", [TicketState.Planned]),
        ("Failed or stopped", [TicketState.Failed, TicketState.Stopped, TicketState.Abandoned]),
        ("Done or dropped", [TicketState.Done, TicketState.Dropped]),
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
    public int NeedsYou => Items.Count(i => i.State is TicketState.NeedsYou or TicketState.InReview);
    public int Done => Items.Count(i => i.State == TicketState.Done);
    public int Planned => Items.Count(i => i.State == TicketState.Planned);
    public int Failed => Items.Count(i => i.State is TicketState.Failed or TicketState.Stopped or TicketState.Abandoned);
    public bool HasNeedsYou => NeedsYou > 0;

    public decimal CostTodayUsd { get; private set; }
    public string CostToday => "$" + CostTodayUsd.ToString("0.00", CultureInfo.InvariantCulture) + " today";

    public string Summary => $"{Running} running · {NeedsYou} need you · {Planned} planned";

    public int BrokenTicketFiles => TicketFiles.Count(f => f.Ticket is null);

    /// <summary>Shown when there is nothing to plan yet.</summary>
    public string? Hint => Items.Count > 0 ? null
        : IsRegistered ? $"No tickets yet. Add Markdown tickets to {TicketStore.Directory(Path)}"
        : "This repository is not added as a project; only its past runs are shown.";

    public string? BrokenFilesText => BrokenTicketFiles > 0
        ? $"{BrokenTicketFiles} ticket file(s) could not be read: " + string.Join("; ", TicketFiles.Where(f => f.Ticket is null).Select(f => $"{System.IO.Path.GetFileName(f.Path)}: {f.Error}"))
        : null;

    public void SetConfig(ProjectConfig? config)
    {
        Config = config;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Rebuilds the plan, reusing row objects so the selection survives refreshes.</summary>
    public void SetPlan(IReadOnlyList<PlanItem> items, decimal costTodayUsd)
    {
        Items = items;
        CostTodayUsd = costTodayUsd;

        var wanted = new List<(string Key, string? Header, PlanItem? Item)>();
        foreach (var (title, states) in Groups)
        {
            var group = items.Where(i => states.Contains(i.State)).ToList();
            if (group.Count == 0)
            {
                continue;
            }

            wanted.Add(("header:" + title, $"{title.ToUpperInvariant()} · {group.Count}", null));
            var ordered = states.Contains(TicketState.Planned)
                ? group.OrderBy(i => i.TicketId, StringComparer.OrdinalIgnoreCase)
                : states.Contains(TicketState.Done)
                    ? group.OrderByDescending(i => i.Decision?.OccurredAt)
                    : group.OrderByDescending(i => i.LatestRun?.StartedAt);
            wanted.AddRange(ordered.Select(i => ("ticket:" + i.TicketId, (string?)null, (PlanItem?)i)));
        }

        if (wanted.Select(w => w.Key).SequenceEqual(Rows.Select(r => r.Key)))
        {
            for (var i = 0; i < wanted.Count; i++)
            {
                Rows[i].Update(wanted[i].Header, wanted[i].Item);
            }
        }
        else
        {
            var existing = Rows.ToDictionary(r => r.Key);
            Rows.Clear();
            foreach (var (key, header, item) in wanted)
            {
                if (existing.TryGetValue(key, out var row))
                {
                    row.Update(header, item);
                }
                else
                {
                    row = item is null ? PlanRowViewModel.ForHeader(header!, 0) : PlanRowViewModel.ForTicket(item, Name);
                    row.Update(header, item);
                }

                Rows.Add(row);
            }
        }

        OnPropertyChanged(string.Empty);
    }
}
