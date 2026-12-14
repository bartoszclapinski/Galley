using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Assistant;
using Galley.Core.Events;
using Galley.Core.Planning;
using Galley.Core.Runs;
using Galley.Desktop.Services;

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

    /// <summary>
    /// A goal the manager says is reached is checked before it ends: Galley starts the acceptance check, an answer of
    /// the Assistant in a conversation of its own (<see cref="Goals.AcceptanceMessage"/>), once per claim. Its verdict
    /// comes back through accept_goal; a paid answer, held to the day's budget like a wake.
    /// </summary>
    private async Task CheckGoalClaimsAsync()
    {
        var now = _now();
        foreach (var project in Projects.Where(p => p.IsRegistered).ToList())
        {
            if (_plans.Goal(project.Path) is not { Claim: not null } goal || Goals.AcceptanceKey(goal) is var key && (_assistant.WokenFor.Contains(key) || _wokenNow.Contains(key)))
            {
                continue;
            }

            if (BudgetRefusal(_config.AssistantBudgetUsd > 0 ? _config.AssistantBudgetUsd : WakePlannedUsd) is not null)
            {
                continue; // tried again on the next refresh; the stop is said by LabStop when it stands
            }

            var conversation = Goals.AcceptanceConversationId(goal);
            var message = Goals.AcceptanceMessage(project.Name, goal);
            _wokenNow.Add(key);
            await _eventLog.AppendAsync(new AssistantMessage { RunId = conversation, OccurredAt = now, Role = Galley.Core.Assistant.Delegation.GalleyRole, Text = message, WokenFor = [key] });
            try
            {
                _launcher.StartAsk(
                    new AskLaunchRequest
                    {
                        ConversationId = conversation, Message = message, Recorded = true,
                        Model = string.IsNullOrWhiteSpace(AssistantModel) ? null : AssistantModel.Trim(),
                        Agent = AssistantAgent == Galley.Core.Agents.AgentNames.ClaudeCode ? null : AssistantAgent,
                        BudgetUsd = _config.AssistantBudgetUsd > 0 ? _config.AssistantBudgetUsd : null,
                    },
                    reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
                StatusText = $"The goal of {project.Name} is said to be reached: the acceptance check is starting…";
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
            {
                await _eventLog.AppendAsync(new AssistantMessage
                {
                    RunId = conversation, OccurredAt = now, Role = Galley.Core.Assistant.Delegation.GalleyRole,
                    Text = $"(The acceptance check could not be started: {e.Message})", WakeFailedFor = [key],
                });
                _wokenNow.Remove(key);
                StatusText = $"The acceptance check of {project.Name}'s goal could not be started: {e.Message}";
            }
        }
    }

    /// <summary>Why a goal itself waits for the owner, or null: its acceptance is disputed, or the check ended without a verdict.</summary>
    private string? GoalNote(GoalState goal) =>
        goal.IsDisputed ? $"the acceptance check refused the goal {goal.Refusals.Count} times: the manager and the check disagree, and it is yours to decide"
        : goal.Claim is not null && _assistant.WokenFor.Contains(Goals.AcceptanceKey(goal))
            && _assistant.Conversations.FirstOrDefault(c => c.Id == Goals.AcceptanceConversationId(goal)) is { IsWaiting: false }
            ? "the acceptance check of the goal ended without a verdict: end the goal yourself, or ask the Assistant to check it again"
        : null;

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
            + (GoalNote(goal) is { } note ? " · " + note
                : goal.Claim is not null ? " · the manager says it is reached; the acceptance check is reading the code"
                : goal.Refusals.Count > 0 ? $" · the acceptance check refused it {goal.Refusals.Count} of {Goals.MaxRefusals} times; the manager plans what was missing"
                : _config.Delegate.Wake ? " · the manager plans the next steps; its plans inside the goal start without you"
                : " · nobody plans the next step: \"Assistant as manager\" is off (Workflow screen)");
    }
}
