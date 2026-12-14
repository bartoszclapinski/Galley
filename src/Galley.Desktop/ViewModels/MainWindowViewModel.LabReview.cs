using Galley.Core.Events;
using Galley.Core.Retro;
using Galley.Core.Runs;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// The lab reviews itself (see <see cref="LabReview"/>), when the owner switched that on: a retro starts by itself
/// when a project's plan is finished, and its proposals that cannot weaken a guard are applied without him. An
/// instruction change becomes a ticket Galley starts at once; when its run is done the change is tried on the earlier
/// tickets it was proposed for, so the owner finds the comparison next to the ticket. Merging it is still the merge
/// gate's business, and the instructions file is protected, so that merge is the owner's.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Proposals handled in this session (the log has them too once decided; this covers the moment between).</summary>
    private readonly HashSet<string> _labHandled = [];

    /// <summary>Instruction tickets the lab review created and still has to start, once the backlog shows them.</summary>
    private readonly List<(string ProjectPath, string TicketId)> _labToStart = [];

    /// <returns>True when something was written to the log or the backlog.</returns>
    private async Task<bool> AdvanceLabReviewAsync()
    {
        if (!_config.Delegate.Retro)
        {
            return false;
        }

        var changed = false;
        foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
        {
            var latest = _retros.Latest(project.Path);

            // What the latest retro proposed and nobody decided: applied when it is safe to.
            if (latest is { Finished: { Error: null } finished })
            {
                foreach (var proposal in finished.Proposals.Where(p => !latest.Decisions.ContainsKey(p.Id) && LabReview.AppliesAlone(p) && _labHandled.Add(latest.RetroId + "|" + p.Id)))
                {
                    try
                    {
                        var outcome = await RetroActions.AcceptAsync(latest, proposal, decidedBy: "galley");
                        if (proposal.Layer == ProposalLayer.Instructions && outcome.Split(' ')[^1] is { Length: > 0 } ticketId)
                        {
                            _labToStart.Add((project.Path, ticketId));
                        }

                        _lastBacklogLoad = DateTimeOffset.MinValue;
                        StatusText = $"Lab review of {project.Name}: {proposal.Id} applied ({outcome}).";
                        changed = true;
                    }
                    catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                    {
                        StatusText = $"Lab review of {project.Name}: {proposal.Id} could not be applied and waits for you ({e.Message}).";
                    }
                }
            }

            // An instruction ticket made above: started once the backlog has it, like a start the owner approved.
            foreach (var pending in _labToStart.Where(t => t.ProjectPath == project.Path).ToList())
            {
                if (project.Items.FirstOrDefault(i => i.TicketId == pending.TicketId) is not { } item)
                {
                    continue; // not loaded yet: the next refresh
                }

                _labToStart.Remove(pending);
                if (item.State != TicketState.Planned)
                {
                    continue;
                }

                try
                {
                    await CarryOutAsync(new AssistantRequested
                    {
                        RunId = "lab-review", RequestId = "lab-" + pending.TicketId, Action = AssistantAction.StartRun, Project = project.Path, TicketId = pending.TicketId,
                        Summary = $"Start {pending.TicketId} (lab review)",
                    });
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                {
                    StatusText = $"Lab review of {project.Name}: {pending.TicketId} could not be started ({e.Message}); it waits in the backlog.";
                }
            }

            // An instruction ticket the lab review made has done its work: before it reaches the owner's merge the
            // change is tried on the earlier tickets it was proposed for (decision 1, guard 1). Once per ticket.
            foreach (var item in project.Items.Where(i => i is { State: TicketState.NeedsYou or TicketState.InReview, LatestRun.Commit: not null }).ToList())
            {
                if (Evaluation.ProposalFor(_retros.Retros, item.TicketId) is not var (madeBy, change)
                    || madeBy.Decisions.GetValueOrDefault(change.Id) is not { DecidedBy: "galley" }
                    || _evaluations.Latest(project.Path, item.TicketId) is not null || !_labEvaluated.Add(project.Path + "|" + item.TicketId))
                {
                    continue;
                }

                var all = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)).ToList();
                var originals = Evaluation.Originals(change, all, project.TicketFiles.Where(f => f.Ticket is not null).Select(f => f.Ticket!.Id));
                // Each repeated run gets what its original had, else the project's amount per run: an evaluation never runs without one.
                var amount = originals.Select(o => o.BudgetUsd ?? 0).DefaultIfEmpty(0).Max() is > 0 and var had ? had : project.Config?.BudgetUsd ?? _config.RunBudgetUsd;
                if (originals.Count == 0 || amount <= 0)
                {
                    StatusText = $"Lab review of {project.Name}: {item.TicketId} was not tried on earlier tickets ({(originals.Count == 0 ? "none of its evidence runs can be repeated" : "no budget per run is set")}); Evaluate on the ticket does it.";
                    continue;
                }

                var trial = new EvaluationLaunchRequest { ProjectPath = project.Path, TicketId = item.TicketId, Repeat = 1, BudgetUsd = amount };
                if (BudgetRefusal(originals.Sum(o => DailyBudget.Planned(amount, o.Agent, project.Config?.ReviewAgent ?? Galley.Core.Agents.AgentNames.ClaudeCode))) is { } notToday)
                {
                    StatusText = $"Lab review of {project.Name}: {item.TicketId} was not tried on earlier tickets: {notToday}";
                    continue;
                }

                try
                {
                    Launch(() => _launcher.StartEvaluation(trial, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason)));
                    StatusText = $"Lab review of {project.Name}: trying {item.TicketId} on {string.Join(", ", originals.Select(o => o.TicketId))}…";
                }
                catch (InvalidOperationException e)
                {
                    StatusText = $"Lab review of {project.Name}: the evaluation of {item.TicketId} did not start: {e.Message}";
                }
            }

            // The plan has nothing left to start and runs ended since the last retro: the next retro.
            if (ProgressOf(project) is not { IsFinished: true } done || !_labRetroFor.Add(done.Plan.Id + "|" + (latest?.RetroId ?? "")))
            {
                continue;
            }

            // Only the plan's own tickets count: the instruction ticket a lab review made is not in the plan, so its
            // run does not call for another review, and another, without end.
            var planned = done.Tickets.Select(t => t.TicketId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path) && planned.Contains(r.TicketId)).ToList();
            if (!LabReview.Due(runs, latest) || RetroBudgetToLaunch is not { } budget)
            {
                continue;
            }

            if (BudgetRefusal(budget == 0 ? 0 : DailyBudget.Planned(budget, RetroAgent, null)) is { } refusal)
            {
                StatusText = $"Lab review of {project.Name} did not start: {refusal}";
                continue;
            }

            try
            {
                var request = new RetroLaunchRequest
                {
                    ProjectPath = project.Path, Agent = RetroAgent,
                    Model = string.IsNullOrWhiteSpace(RetroModel) ? DefaultRetroModel(RetroAgent) : RetroModel.Trim(), BudgetUsd = budget,
                };
                Launch(() => _launcher.StartRetro(request, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason)));
                StatusText = $"Lab review of {project.Name}: the plan is finished, a retro is starting…";
            }
            catch (InvalidOperationException e)
            {
                StatusText = $"Lab review of {project.Name} did not start: {e.Message}";
            }
        }

        return changed;
    }

    /// <summary>Instruction tickets an evaluation was started (or found impossible) for in this session.</summary>
    private readonly HashSet<string> _labEvaluated = [];

    /// <summary>Plans a retro was started (or found not due) for in this session, with the retro that was the latest then.</summary>
    private readonly HashSet<string> _labRetroFor = [];
}
