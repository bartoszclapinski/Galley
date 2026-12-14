using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Core.Review;

/// <summary>Why a pull request is not merged at the Assistant's request.</summary>
/// <param name="Later">It may pass by itself in a moment (checks still running, GitHub still working it out).</param>
public sealed record MergeRefusal(string Reason, bool Later = false);

/// <summary>
/// What must hold before Galley merges a pull request because the Assistant asked, not because the owner clicked
/// Merge: the work was checked and reviewed, nothing is open, and GitHub would take it. The owner's own Merge button
/// is not bound by this (he can merge anyway); the Assistant has no "anyway".
/// </summary>
public static class MergeGate
{
    /// <summary>Null when the merge may go ahead.</summary>
    /// <param name="protectedChanges">Changed files that are protected (<see cref="ProtectedPaths.Changed"/>).</param>
    /// <param name="allowUnchecked">
    /// The owner's switch (<see cref="Projects.DelegateSettings.MergeUnchecked"/>): work that neither a command nor
    /// GitHub checked may go in on its clean review alone. A check that ran and failed is refused all the same.
    /// </param>
    public static MergeRefusal? Refusal(PlanItem item, PullRequestStatus status, IReadOnlyList<string> protectedChanges, bool allowUnchecked = false)
    {
        if (item is not { State: TicketState.InReview, PullRequestNumber: { } number, LatestRun: { Status: not RunStatus.Running } run })
        {
            return new($"{item.TicketId} has no open pull request with finished work.");
        }

        if (!status.IsOpen)
        {
            return new($"pull request #{number} is {status.State.ToLowerInvariant()} on GitHub.");
        }

        if (run.Review is not { Error: null } review)
        {
            return new("the latest run has no review, and only reviewed work is merged without the owner.");
        }

        if (review.Intent.Count == 0)
        {
            return new("the ticket has no Intent lines, so the review had nothing to measure the work against.");
        }

        if (review.Intent.Where(v => v.Status != IntentStatus.Met).ToList() is { Count: > 0 } unmet)
        {
            return new($"the reviewer did not find the intent met ({unmet.Count} line{(unmet.Count == 1 ? "" : "s")} partly met or missed).");
        }

        if (run.OpenFindings.Count > 0)
        {
            return new($"the review has {run.OpenFindings.Count} open finding{(run.OpenFindings.Count == 1 ? "" : "s")}.");
        }

        if (run.Check is { Passed: false } check)
        {
            return new($"the project's check ({check.Command}) failed.");
        }

        if (protectedChanges.Count > 0)
        {
            return new($"it changes protected files ({string.Join(", ", protectedChanges)}); the owner looks at those himself.");
        }

        if (status.HasConflicts)
        {
            return new("the pull request conflicts with the base branch.");
        }

        if (status.ChecksRunning)
        {
            return new("GitHub is still running the pull request's checks.", Later: true);
        }

        if (status.ChecksFailed)
        {
            return new($"a check of the pull request did not pass ({string.Join(", ", status.Checks)}).");
        }

        if (run.Check is null && status.Checks.Count == 0 && !allowUnchecked)
        {
            return new("nothing checked this work: the project has no check and the pull request has none on GitHub.");
        }

        if (status.Mergeable != "MERGEABLE")
        {
            return new("GitHub has not worked out yet whether the pull request can be merged.", Later: true);
        }

        return status.MergeState switch
        {
            "BLOCKED" => new("GitHub refuses the merge: a rule of the repository is not met (a required check or a required review)."),
            "BEHIND" => new("the branch is behind the base branch and the repository requires it to be up to date."),
            "DRAFT" => new("the pull request is a draft."),
            "DIRTY" => new("the pull request conflicts with the base branch."),
            _ => null,
        };
    }

    /// <summary>Reads the pull request's state from GitHub and the changed files from git, then decides.</summary>
    /// <param name="readChanges">How a run's changed files are read; default: git.</param>
    public static async Task<MergeRefusal?> RefusalAsync(
        PlanItem item, IReadOnlyList<string>? projectProtected, IPullRequests pullRequests,
        Func<RunSummary, Task<(string BaseRef, IReadOnlyList<FileChange> Files)>>? readChanges = null, bool allowUnchecked = false)
    {
        if (item is not { State: TicketState.InReview, PullRequestNumber: { } number, LatestRun: { RepositoryRoot: { } root, Branch: not null, BaseCommit: not null } run })
        {
            return new($"{item.TicketId} has no open pull request with finished work.");
        }

        readChanges ??= async r =>
        {
            var baseRef = await GitChanges.BaseRefAsync(r.RepositoryRoot!, r.BaseBranch, r.BaseCommit!);
            return (baseRef, await GitChanges.FilesAsync(r.RepositoryRoot!, baseRef, r.Branch!));
        };
        var status = await pullRequests.StatusAsync(root, number);
        var (_, files) = await readChanges(run);
        return Refusal(item, status, ProtectedPaths.Changed(files.Select(f => f.Path), projectProtected), allowUnchecked);
    }
}
