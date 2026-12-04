using CommunityToolkit.Mvvm.Input;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>Cleaning a project up: worktrees of finished tickets and evaluations, merged and evaluation branches. Always asked first.</summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Where the agent tools keep their own records of a working directory (set by the app; tests leave it out).</summary>
    public Func<string, IReadOnlyList<string>>? AgentSessionRecords { get; set; }

    /// <summary>For tests: how the plan is checked against git before the question (default: git).</summary>
    public Func<IReadOnlyList<CleanupItem>, Task<IReadOnlyList<CleanupItem>>> InspectCleanup { get; set; } = CleanupPlan.InspectAsync;

    [RelayCommand]
    private async Task CleanUp()
    {
        if (IsBusy || SelectedProject is not { IsRegistered: true } project)
        {
            return;
        }

        var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path));
        var plan = await InspectCleanup(CleanupPlan.Build(project.Items, runs, _isHostAlive, AgentSessionRecords));
        if (plan.Count == 0)
        {
            StatusText = $"Nothing to clean up in {project.Name}.";
            return;
        }

        // Deleting is in the hard minimum: it always asks, whatever the confirmation settings say.
        _confirmingCleanup = true;
        _confirmingPlan = false;
        _pendingAllowed = null; // this question stands on its own: not on the condition or the ticket of one asked before
        _pendingTarget = null;
        _pendingAction = async () =>
        {
            var problems = await new CleanupActions(_eventLog).RunAsync(plan, "desktop");
            StatusText = problems.Count == 0
                ? $"Removed {CleanupPlan.Describe(plan)}."
                : $"Removed all but {problems.Count}: {problems[0]}";
        };
        ConfirmText = $"Remove {CleanupPlan.Describe(plan)} of {project.Name}? Worktrees of merged and dropped tickets and of evaluations go; "
            + "merged and evaluation branches are deleted, a dropped ticket keeps its branch, GitHub is not touched. "
            + (plan.Any(p => p.AgentRecords.Count > 0) ? "The agents' own session records of these worktrees (in your user folder) go too; Galley keeps its copy of every run. " : "")
            + CleanupPlan.Warnings(plan)
            + "This cannot be undone.";
    }
}
