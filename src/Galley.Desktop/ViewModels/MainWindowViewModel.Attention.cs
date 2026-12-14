using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Planning;
using Galley.Core.Projects;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// Telling the owner outside the window that the lab stopped (see <see cref="LabStop"/>): a project with a started
/// plan or a goal has nothing running and waits for him, or its goal ended. Each stop is said once, after it stood
/// for <see cref="LabStop.Quiet"/>; the window turns it into a flashing taskbar button, a title and a sound.
/// Nothing leaves the machine.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Raised once per stop, with one line for the owner.</summary>
    public event Action<string>? LabStopped;

    /// <summary>The stops said and not yet seen, newest last; the window's title shows it until the owner comes back.</summary>
    [ObservableProperty] public partial string LabStoppedText { get; set; } = "";

    /// <summary>The owner is back at the window: what was said is seen.</summary>
    public void SeenLabStops() => LabStoppedText = "";

    private readonly Dictionary<string, (string Reason, DateTimeOffset Since, bool Said)> _labStops = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _goalEndsSaid = [];
    private bool _labStopsPrimed;

    private void AnnounceLabStops()
    {
        var now = _now();
        foreach (var project in Projects.Where(p => p.IsRegistered))
        {
            // A goal that ended while the app was open: reached, out of budget, or ended by the manager.
            foreach (var goal in _plans.AllGoals.Where(g => g.Ended is { EndedBy: not "desktop" } && ProjectPaths.Same(g.Set.ProjectPath, project.Path) && _goalEndsSaid.Add(g.Id)))
            {
                if (_labStopsPrimed)
                {
                    Say($"{project.Name}: the goal {(goal.Ended!.Reached ? "is reached" : "ended")}. {goal.Ended.Summary}".Trim());
                }
            }

            var pending = _plans.Pending(project.Path);
            var checkedNow = project.Items
                .Where(i => _pullRequestStatus.GetValueOrDefault(Key(project.Path, i.TicketId)) is { IsOpen: true, ChecksRunning: true })
                .Select(i => i.TicketId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var reason = LabStop.Reason(
                ProgressOf(project), _plans.Goal(project.Path) is not null,
                pending is not null && _planCards.GetValueOrDefault(pending.Id)?.GoalNote is { Length: > 0 },
                project.Items.Any(i => i.State == TicketState.Running), _config.Delegate.Wake, DefaultTicketBudget(project), checkedNow,
                _held.Waiting(project.Path).FirstOrDefault(h => h.HeldBy == HeldByPlan)?.Reason,
                _plans.Goal(project.Path) is { } active ? GoalNote(active) : null);

            if (reason is null)
            {
                _labStops.Remove(project.Path);
            }
            else if (!_labStops.TryGetValue(project.Path, out var known) || known.Reason != reason)
            {
                // What already stood when the app was opened is on the screen he is looking at: not said again.
                _labStops[project.Path] = (reason, now, Said: !_labStopsPrimed);
            }
            else if (!known.Said && now - known.Since >= LabStop.Quiet)
            {
                _labStops[project.Path] = known with { Said = true };
                Say($"{project.Name} stopped: {reason}.");
            }
        }

        _labStopsPrimed = true;
    }

    private void Say(string line)
    {
        LabStoppedText = LabStoppedText.Length == 0 ? line : LabStoppedText + " · " + line;
        LabStopped?.Invoke(line);
    }
}
