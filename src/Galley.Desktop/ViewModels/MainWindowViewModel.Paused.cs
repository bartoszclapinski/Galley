using CommunityToolkit.Mvvm.Input;
using Galley.Core.Events;
using Galley.Core.Runs;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// What waits for the owner because of a limit of his own. Two kinds:
/// runs a limit paused while they worked (the run's budget, the day's budget, the time limit; their work is
/// committed), and work that today's budget did not cover (a run, a round, a review, a retro, an evaluation;
/// it is held instead of refused), whoever asked for it: he in the app, the Assistant with his approval, an
/// approved plan, or a galley command in a terminal. He resumes it here. One thing goes on by itself: a ticket
/// an approved plan could not start within a day's budget is started by the plan again on a later day.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly HeldWorkProjection _held = new();

    private IReadOnlyList<PlanItem> PausedTickets => SelectedProject is { IsRegistered: true } project
        ? project.Items.Where(i => i is { State: TicketState.Stopped, SourcePath: not null, LatestRun: { PausedBy: not null, WorktreePath: not null } } && !IsStarting(project.Path, i)).ToList()
        : [];

    private IReadOnlyList<WorkHeld> HeldWork => SelectedProject is { IsRegistered: true } project ? _held.Waiting(project.Path) : [];

    public bool HasPaused => PausedTickets.Count + HeldWork.Count > 0;

    /// <summary>What Discard waiting takes out: a plan's tickets are not among it (Cancel plan is how a plan is given up).</summary>
    private IReadOnlyList<WorkHeld> Discardable => HeldWork.Where(h => h.HeldBy != HeldByPlan).ToList();

    private const string HeldByPlan = "plan";

    public bool HasHeld => Discardable.Count > 0;

    public string ResumePausedText => $"Resume paused · {PausedTickets.Count + HeldWork.Count}";

    public string DiscardHeldText => $"Discard waiting · {Discardable.Count}";

    /// <summary>Why what waits cannot go on yet (the day's budget still does not cover it), or null.</summary>
    public string? ResumeBlockedReason
    {
        get
        {
            var (paused, held) = (PausedTickets, HeldWork);
            if (paused.Count + held.Count == 0)
            {
                return null;
            }

            // Work with a budget of its own holds it for the day; work without takes what is left of the day.
            if (BudgetRefusal(paused.Sum(i => i.LatestRun!.BudgetUsd ?? 0) + held.Sum(h => h.PlannedUsd)) is { } refusal)
            {
                return refusal;
            }

            var needsRest = paused.Any(i => i.LatestRun!.BudgetUsd is null && Galley.Core.Agents.AgentNames.ReportsCost(i.LatestRun.Agent)) || held.Any(h => h.OpenBudget);
            return needsRest ? NothingLeftToday() : null;
        }
    }

    /// <summary>Said when work without a budget of its own would start with nothing left of the day; null when something is left or no daily budget is set.</summary>
    private string? NothingLeftToday()
    {
        var (spent, reserved) = DailyBudget.Today(_projection.Runs, CostSummary.Other(_retros, _assistant), _now(), TimeZoneInfo.Local, _isHostAlive);
        return DailyBudget.Left(_config.DailyBudgetUsd, spent, reserved) is < 0.05m
            ? $"Nothing is left of today's budget ({Money(_config.DailyBudgetUsd)}): {Money(spent)} spent, {Money(reserved)} held by running work. Raise it on the Usage screen, or resume tomorrow."
            : null;
    }

    public bool CanResumePaused => HasPaused && !IsBusy && ResumeBlockedReason is null;

    public string ResumePausedTip => ResumeBlockedReason
        ?? "Go on with what a limit stopped: "
           + string.Join(", ", PausedTickets.Select(i => $"{i.TicketId} (paused)").Concat(HeldWork.Select(h => $"{h.Summary} (waiting)"))) + ".";

    /// <summary>
    /// Records work that today's budget does not cover as waiting, instead of refusing it. One piece of work of a
    /// kind per ticket: asking twice does not queue it twice.
    /// </summary>
    /// <returns>What happened, in one line (also shown in the status bar).</returns>
    private async Task<string> HoldAsync(
        ProjectViewModel project, string kind, string? ticketId, string summary, IReadOnlyList<string> arguments,
        decimal plannedUsd, bool openBudget, string reason, bool sendBack = false, string? note = null, string heldBy = "desktop")
    {
        if (_held.Waiting(project.Path).Any(h => h.Kind == kind && h.TicketId == ticketId))
        {
            return StatusText = $"{summary} already waits; Resume paused starts it.";
        }

        await _eventLog.AppendAsync(new WorkHeld
        {
            RunId = HeldWorkProjection.NewId(), ProjectPath = project.Path, Kind = kind, TicketId = ticketId, Summary = summary,
            Arguments = arguments, PlannedUsd = plannedUsd, OpenBudget = openBudget, SendBack = sendBack, Note = note, Reason = reason, HeldBy = heldBy,
        });
        await RefreshAsync();
        return StatusText = $"{summary} waits: {reason} Resume paused starts it.";
    }

    /// <summary>A stopped run goes on where it stopped: the same worktree, the agent's same session, the same round.</summary>
    private void GoOn(ProjectViewModel project, Galley.Core.Projects.ProjectConfig config, PlanItem item)
    {
        var run = item.LatestRun!;
        _launcher.Start(
            new LaunchRequest
            {
                TicketPath = item.SourcePath!,
                ProjectPath = project.Path,
                Agent = run.Agent,
                Model = run.RequestedModel,
                BudgetUsd = run.BudgetUsd ?? 0, // none of its own: what is left of the day, or no limit
                Allow = config.Allow,
                ContinueRunId = run.RunId,
                Resume = true,
            },
            StartFailed(project.Path, item.TicketId));
        MarkStarting(project.Path, item);
    }

    /// <summary>Resumes everything that waits in the project. Always the owner's click: nothing resumes by itself.</summary>
    [RelayCommand]
    private async Task ResumePaused()
    {
        if (!CanResumePaused || SelectedProject is not { Config: { } config } project)
        {
            StatusText = ResumeBlockedReason ?? StatusText;
            return;
        }

        var resumed = new List<string>();
        var skipped = new List<string>();
        IsBusy = true;
        try
        {
            foreach (var item in PausedTickets)
            {
                GoOn(project, config, item);
                resumed.Add(item.TicketId);
            }

            foreach (var held in HeldWork)
            {
                // What was asked for may have been overtaken (merged, dropped, started another way, another round):
                // it is then taken out of the queue, never started.
                var item = held.TicketId is { } id ? project.Items.FirstOrDefault(i => i.TicketId == id) : null;
                if (HeldWorkProjection.Overtaken(held, item) is { } overtaken)
                {
                    await _eventLog.AppendAsync(new WorkReleased { RunId = held.RunId, Started = false, ReleasedBy = "desktop", Outcome = $"No longer possible: {overtaken}." });
                    skipped.Add($"{held.Summary} ({overtaken})");
                    continue;
                }

                var at = DateTimeOffset.UtcNow; // before the round starts, so a send back belongs to the run it judged
                _launcher.StartArguments(project.Path, held.Arguments,
                    item is null ? reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason) : StartFailed(project.Path, item.TicketId));
                if (item is not null)
                {
                    MarkStarting(project.Path, item);
                }

                if (held.SendBack && item is not null)
                {
                    await _review.RecordSendBackAsync(item, held.Note, decidedBy: held.HeldBy == "assistant" ? "assistant" : "desktop", at: at);
                }

                if (held.Kind == "run" && ProgressOf(project) is { IsActive: true } plan
                    && plan.Tickets.FirstOrDefault(t => string.Equals(t.TicketId, held.TicketId, StringComparison.OrdinalIgnoreCase)) is { } planned)
                {
                    _planStarting[PlanKey(project.Path, planned.TicketId)] = (_now(), held.PlannedUsd); // on its way: the plan does not start it again
                }

                await _eventLog.AppendAsync(new WorkReleased { RunId = held.RunId, Started = true, ReleasedBy = "desktop" });
                resumed.Add(held.Summary);
            }

            StatusText = $"Resuming {string.Join(", ", resumed)}…" + (skipped.Count > 0 ? $" Dropped from the queue: {string.Join(", ", skipped)}." : "");
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            StatusText = $"Could not resume{(resumed.Count > 0 ? $" all (started: {string.Join(", ", resumed)})" : "")}: {e.Message}";
        }
        finally
        {
            await RefreshAfterActionAsync();
            IsBusy = false;
        }
    }

    /// <summary>Takes what waits for the budget out of the queue without starting it. Paused runs are not touched.</summary>
    [RelayCommand]
    private async Task DiscardHeld()
    {
        var held = Discardable;
        foreach (var work in held)
        {
            await _eventLog.AppendAsync(new WorkReleased { RunId = work.RunId, Started = false, ReleasedBy = "desktop", Outcome = "Discarded by the owner." });
        }

        await RefreshAsync();
        StatusText = held.Count == 0 ? StatusText : $"Discarded: {string.Join(", ", held.Select(h => h.Summary))}.";
    }

    /// <summary>Marks the tickets whose run or round waits, so the table says so.</summary>
    private void ApplyHeld()
    {
        foreach (var project in Projects)
        {
            var waiting = project.IsRegistered ? _held.Waiting(project.Path).Where(h => h.TicketId is not null).Select(h => h.TicketId!).ToHashSet() : [];
            foreach (var row in project.Rows.Where(r => r.IsTicket))
            {
                row.SetHeld(waiting.Contains(row.TicketId));
            }
        }
    }

    private void NotifyPaused()
    {
        foreach (var name in (string[])[nameof(HasPaused), nameof(HasHeld), nameof(ResumePausedText), nameof(DiscardHeldText), nameof(ResumeBlockedReason),
                     nameof(CanResumePaused), nameof(ResumePausedTip), nameof(StartHoldNote)])
        {
            OnPropertyChanged(name);
        }
    }
}
