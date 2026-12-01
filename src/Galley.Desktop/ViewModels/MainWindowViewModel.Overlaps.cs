using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// Coordination between a project's open tickets: which change the same files, which would really conflict
/// (a merge test in memory), which to merge first, and updating a ticket with the base after another was merged.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan OverlapScanInterval = TimeSpan.FromSeconds(15);

    /// <summary>The note a ticket gets when it is updated with the base.</summary>
    public const string UpdateWithBaseNote =
        "Only bring this branch up to date: the latest base branch was merged into it. Resolve the conflicts so that both the base's changes and this ticket's work are kept; change nothing else.";

    private readonly OverlapDetector _overlapDetector = new();
    private readonly Dictionary<string, OverlapMap> _overlaps = [];
    private Func<IReadOnlyList<PlanItem>, Task<OverlapMap>>? _findOverlaps;
    private DateTimeOffset _lastOverlapScan = DateTimeOffset.MinValue;
    private bool _scanningOverlaps;

    /// <summary>For tests: how overlaps are found (default: git).</summary>
    public Func<IReadOnlyList<PlanItem>, Task<OverlapMap>> FindOverlaps
    {
        get => _findOverlaps ??= items => _overlapDetector.FindAsync(items);
        set
        {
            _findOverlaps = value;
            _lastOverlapScan = DateTimeOffset.MinValue; // a new way of finding them: scan again now
        }
    }

    public ObservableCollection<string> OverlapLines { get; } = [];

    [ObservableProperty] public partial bool HasOverlaps { get; set; }
    [ObservableProperty] public partial string MergeOrderHint { get; set; } = "";
    [ObservableProperty] public partial string InProgressText { get; set; } = "";

    /// <summary>The Runs table's warning (prototype: OVERLAP) about the first pair of tickets that would conflict.</summary>
    [ObservableProperty] public partial string OverlapBanner { get; set; } = "";

    public bool HasOverlapBanner => OverlapBanner.Length > 0;

    partial void OnOverlapBannerChanged(string value) => OnPropertyChanged(nameof(HasOverlapBanner));

    /// <summary>Asks the Assistant which order to merge the overlapping tickets in.</summary>
    [RelayCommand]
    private void AskToSequence()
    {
        IsAssistantOpen = true;
        AskSuggestion("Which tickets overlap, and in which order should I merge them?");
    }

    /// <summary>The ticket's branch no longer merges cleanly into its base (GitHub says so, or the merge test does).</summary>
    public bool CanUpdateWithBase => !IsBusy && Ticket is { State: TicketState.NeedsYou or TicketState.InReview, SourcePath: not null, LatestRun.WorktreePath: not null }
        && SendBackBlockedReason is null // it is a new round like any other: same rules, same budget
        && (PullRequestHasConflicts || CurrentOverlaps?.Work(Ticket.TicketId) is { BaseConflicts.Count: > 0 });

    private OverlapMap? CurrentOverlaps => SelectedProject is { } p ? _overlaps.GetValueOrDefault(p.Path) : null;

    /// <summary>Part of the merge question: who will conflict after this merge.</summary>
    private string AfterMergeWarning
    {
        get
        {
            if (Ticket is not { } item || CurrentOverlaps is not { } map)
            {
                return "";
            }

            var hurt = map.Of(item.TicketId).Where(o => o.Conflicts).ToList();
            return hurt.Count == 0 ? ""
                : "After this merge " + string.Join("; ", hurt.Select(o => $"{o.Other(item.TicketId)} will conflict in {string.Join(", ", o.ConflictFiles!)}"))
                  + " — update it with the base afterwards. ";
        }
    }

    /// <summary>Sends the ticket back only to merge the latest base and resolve the conflicts (a new round; costs a run).</summary>
    [RelayCommand]
    private Task UpdateWithBase() => RequestAsync(() => CanUpdateWithBase, _config.Confirm.SendBack || AtRoundLimit,
        () => (AtRoundLimit ? $"{Ticket?.TicketId} has had {Ticket?.LatestRun?.Round} rounds and the round limit is {_config.RoundLimit}. " : "")
            + $"Update {Ticket?.TicketId} with the latest base branch (a new round that only resolves the conflicts)?",
        () => StartNextRoundAsync(UpdateWithBaseNote, mergeBase: true));

    /// <summary>Scans the projects' open tickets now and then, in the background; git calls take a moment.</summary>
    private async Task ScanOverlapsAsync()
    {
        if (_scanningOverlaps || _now() - _lastOverlapScan < OverlapScanInterval)
        {
            return;
        }

        _scanningOverlaps = true;
        _lastOverlapScan = _now();
        try
        {
            foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
            {
                var open = project.Items.Where(i => OverlapDetector.IsOpen(i.State)).ToList();
                _overlaps[project.Path] = open.Count == 0 ? OverlapMap.Empty : await FindOverlaps(open);
            }
        }
        catch (Exception e) when (e is GitException or IOException)
        {
            // keep the last known overlaps
        }
        finally
        {
            _scanningOverlaps = false;
        }

        ApplyOverlaps();
    }

    /// <summary>Badges on the plan rows and the selected ticket's overlap section.</summary>
    private void ApplyOverlaps()
    {
        foreach (var project in Projects)
        {
            var map = _overlaps.GetValueOrDefault(project.Path) ?? OverlapMap.Empty;
            foreach (var row in project.Rows.Where(r => r.IsTicket))
            {
                var mine = map.Of(row.TicketId).ToList();
                var conflicts = mine.Where(o => o.Conflicts).Select(o => o.Other(row.TicketId)).ToList();
                var shared = mine.Where(o => !o.Conflicts).Select(o => o.Other(row.TicketId)).ToList();
                row.SetOverlap(
                    conflicts.Count > 0 ? "⚠ " + Short(conflicts) : shared.Count > 0 ? "≈ " + Short(shared) : "",
                    conflicts.Count > 0);
            }
        }

        var lines = new List<string>();
        var hint = "";
        var inProgress = "";
        if (Ticket is { } item && CurrentOverlaps is { } current)
        {
            if (current.Work(item.TicketId) is { BaseConflicts.Count: > 0 } work)
            {
                lines.Add($"Conflicts with the latest base branch in {string.Join(", ", work.BaseConflicts)}.");
            }

            if (current.Work(item.TicketId) is { NotCompared: { } unknown })
            {
                lines.Add($"Not compared with the base branch or other tickets, so conflicts are not known: {unknown.Trim()}");
            }

            // Tickets with the same kind of overlap on the same files share one line.
            foreach (var group in current.Of(item.TicketId).GroupBy(o => o.ConflictFiles switch
                     {
                         null => "running|" + string.Join(", ", o.SharedFiles),
                         { Count: 0 } => "clean|" + string.Join(", ", o.SharedFiles),
                         var files => "conflict|" + string.Join(", ", files),
                     }))
            {
                var others = string.Join(", ", group.Select(o => o.Other(item.TicketId)));
                var (kind, files) = (group.Key[..group.Key.IndexOf('|')], group.Key[(group.Key.IndexOf('|') + 1)..]);
                var many = group.Count() > 1;
                lines.Add(kind switch
                {
                    "running" => $"{others} (still running) {(many ? "change" : "changes")} the same files: {files}.",
                    "clean" => $"{others} {(many ? "change" : "changes")} the same files ({files}) but merge cleanly with this ticket.",
                    _ => $"{others} would conflict with this ticket in {files}.",
                });
            }

            foreach (var overlap in current.Of(item.TicketId))
            {
                var other = overlap.Other(item.TicketId);
                if (current.MergeFirst(overlap) is { } first && hint.Length == 0)
                {
                    hint = first == item.TicketId
                        ? $"Suggested order: merge this ticket before {other}, then update {other} with the base."
                        : $"Suggested order: merge {other} first, then update this ticket with the base.";
                }
            }

            if (item.State is TicketState.Planned or TicketState.Failed or TicketState.Stopped or TicketState.Abandoned)
            {
                var others = current.Open.Where(w => w.TicketId != item.TicketId && w.Files.Count > 0).ToList();
                inProgress = others.Count == 0 ? ""
                    : "In progress in this project: " + string.Join("; ", others.Select(w => $"{w.TicketId} ({string.Join(", ", w.Files.Take(4))}{(w.Files.Count > 4 ? ", …" : "")})"))
                      + ". If this ticket touches the same files, it may conflict.";
            }
        }

        if (!lines.SequenceEqual(OverlapLines))
        {
            OverlapLines.Clear();
            foreach (var line in lines)
            {
                OverlapLines.Add(line);
            }
        }

        HasOverlaps = lines.Count > 0;
        var conflict = CurrentOverlaps?.Overlaps.FirstOrDefault(o => o.Conflicts);
        OverlapBanner = conflict is null || IsAllProjects ? ""
            : $"{conflict.TicketA} and {conflict.TicketB} both change {string.Join(", ", conflict.ConflictFiles!.Take(2))}{(conflict.ConflictFiles!.Count > 2 ? ", …" : "")}, "
              + $"so {(CurrentOverlaps!.MergeFirst(conflict) == conflict.TicketA ? conflict.TicketB : conflict.TicketA)} will conflict on merge"
              + (CurrentOverlaps.Overlaps.Count(o => o.Conflicts) > 1 ? $" ({CurrentOverlaps.Overlaps.Count(o => o.Conflicts) - 1} more pair(s))." : ".");
        MergeOrderHint = hint;
        InProgressText = inProgress;
        OnPropertyChanged(nameof(CanUpdateWithBase));
    }

    private static string Short(IReadOnlyList<string> ids) => ids.Count <= 2 ? string.Join(" ", ids) : $"{ids[0]} {ids[1]} +{ids.Count - 2}";
}
