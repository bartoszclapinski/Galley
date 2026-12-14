using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Assistant;
using Galley.Core.Events;
using Galley.Core.Planning;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// A project's goal (see <see cref="Goals"/>): shown as a strip above the plan, ended by the owner there, and
/// carried on every refresh: the manager's plans that fit the goal are approved and started without the owner, and
/// the goal ends by itself when its budget is used up.
/// </summary>
public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGoal))]
    public partial string GoalText { get; set; } = "";

    [ObservableProperty] public partial string GoalProgressText { get; set; } = "";

    public bool HasGoal => GoalText.Length > 0;

    private decimal GoalSpent(ProjectViewModel project, GoalState goal) =>
        Goals.SpentUsd(goal, _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)), _isHostAlive);

    /// <summary>The owner ends the goal: plans in progress go on, but no further plan is approved without him.</summary>
    [RelayCommand]
    private Task EndGoal() => !IsBusy && SelectedProject is { IsRegistered: true } project && _plans.Goal(project.Path) is { } goal
        ? RunActionAsync(async () =>
        {
            await _eventLog.AppendAsync(new GoalEnded { RunId = goal.Id, Reached = false, Summary = "Ended by the owner.", EndedBy = "desktop" });
            StatusText = $"The goal of {project.Name} is ended. A plan in progress goes on; the next one waits for your approval.";
        })
        : Task.CompletedTask;

    /// <summary>Sets the goal the Assistant asked for and the owner approved.</summary>
    private async Task<string> SetGoalAsync(ProjectViewModel project, string? text, decimal? budgetUsd)
    {
        if (string.IsNullOrWhiteSpace(text) || budgetUsd is not > 0)
        {
            throw new InvalidOperationException("A goal needs a text and a budget above 0.");
        }

        await _eventLog.AppendAsync(new GoalSet
        {
            RunId = $"goal-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
            OccurredAt = _now(), ProjectPath = project.Path, Text = text.Trim(), BudgetUsd = budgetUsd.Value, SetBy = "desktop",
        });
        return FormattableString.Invariant($"{project.Name} has a goal with a budget of ${budgetUsd.Value:0.00}. ")
            + (_config.Delegate.Wake ? "The manager plans towards it; its plans inside the goal start without your approval."
                : "Switch on \"Assistant as manager\" on the Workflow screen: without it nobody is woken to plan the next step.");
    }

    /// <summary>
    /// On every refresh: a plan the manager proposed for a project with a goal is approved and started when it fits
    /// the goal, and a goal whose budget is used up ends.
    /// </summary>
    /// <returns>True when something was written to the log.</returns>
    private async Task<bool> AdvanceGoalsAsync()
    {
        var changed = false;
        foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
        {
            if (_plans.Goal(project.Path) is not { } goal)
            {
                continue;
            }

            var spent = GoalSpent(project, goal);
            if (spent >= goal.Set.BudgetUsd)
            {
                await _eventLog.AppendAsync(new GoalEnded
                {
                    RunId = goal.Id, Reached = false, EndedBy = "galley",
                    Summary = FormattableString.Invariant($"Its budget is used up (${spent:0.00} of ${goal.Set.BudgetUsd:0.00})."),
                });
                changed = true;
                continue;
            }

            if (_plans.Pending(project.Path) is not { } plan || ProgressOf(project) is { IsActive: true })
            {
                continue;
            }

            if (Goals.Refusal(goal, spent, plan.Proposed) is { } refusal)
            {
                // It waits for the owner like any other plan; its card says why the goal did not approve it.
                CardFor(plan, project).GoalNote = $"Not started under the project's goal, so it waits for you: {refusal}.";
                continue;
            }

            try
            {
                var ids = await ApprovePlanAsync(project, plan, plan.Proposed, decidedBy: "goal");
                StatusText = $"Approved under the goal of {project.Name}: \"{plan.Proposed.Goal}\" ({string.Join(", ", ids.Values)}). Galley starts its runs in order.";
                changed = true;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                CardFor(plan, project).GoalNote = $"Could not be started under the project's goal, so it waits for you: {e.Message}";
            }
        }

        return changed;
    }

    /// <summary>The strip of the project on screen.</summary>
    private void RefreshGoalView()
    {
        if (SelectedProject is not { IsRegistered: true } project || _plans.Goal(project.Path) is not { } goal)
        {
            (GoalText, GoalProgressText) = ("", "");
            return;
        }

        GoalText = goal.Set.Text;
        GoalProgressText = FormattableString.Invariant($"${GoalSpent(project, goal):0.00} of ${goal.Set.BudgetUsd:0.00} spent")
            + (_config.Delegate.Wake ? " · the manager plans the next steps; its plans inside the goal start without you"
                : " · nobody plans the next step: \"Assistant as manager\" is off (Workflow screen)");
    }
}
