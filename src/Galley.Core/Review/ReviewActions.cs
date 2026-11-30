using System.Globalization;
using System.Text;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Core.Review;

/// <summary>
/// The owner's decisions about a ticket's result, carried out through GitHub pull requests and
/// recorded in the event log. Every method here is called on the owner's explicit action, mirrors what he
/// already did on GitHub, or carries out a request of the Assistant that he approved or delegated (a merge
/// then only past <see cref="MergeGate"/>).
/// </summary>
/// <param name="branchHead">
/// Where a run's branch stands locally, for runs recorded before a run's head was kept (default: asks git).
/// </param>
public sealed class ReviewActions(IEventLog eventLog, IPullRequests pullRequests, Func<RunSummary, Task<string?>>? branchHead = null)
{
    private readonly Func<RunSummary, Task<string?>> _branchHead = branchHead ?? LocalBranchHeadAsync;

    private static async Task<string?> LocalBranchHeadAsync(RunSummary run)
    {
        if (run is not { RepositoryRoot: { } root, Branch: { } branch } || !Directory.Exists(root))
        {
            return null;
        }

        var (exitCode, head, _) = await GitCli.TryRunAsync(root, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}");
        return exitCode == 0 && head.Trim().Length > 0 ? head.Trim() : null;
    }

    /// <summary>
    /// Pushes the ticket's branch and opens a pull request against the branch the run started from, or against
    /// the repository's default branch when that branch is gone from GitHub (it was merged and deleted there).
    /// </summary>
    public async Task<PullRequestRef> OpenPullRequestAsync(PlanItem item)
    {
        var run = LatestFinishedRun(item);
        if (item.PullRequestNumber is not null)
        {
            throw new InvalidOperationException($"{item.TicketId} already has pull request #{item.PullRequestNumber}.");
        }

        var repository = await pullRequests.RepositoryAsync(run.RepositoryRoot!)
            ?? throw new GitException("This project has no GitHub repository (no GitHub 'origin' remote), so its work cannot be reviewed in a pull request.");
        var baseBranch = run.BaseBranch ?? repository.DefaultBranch;
        if (baseBranch != repository.DefaultBranch && !await pullRequests.BranchExistsAsync(run.RepositoryRoot!, baseBranch))
        {
            baseBranch = repository.DefaultBranch; // the run started from a branch that no longer exists on GitHub
        }

        var pushed = await pullRequests.PushAsync(run.RepositoryRoot!, run.Branch!);
        await eventLog.AppendAsync(new BranchPushed { RunId = run.RunId, Branch = run.Branch!, Commit = pushed });

        var pr = await pullRequests.OpenAsync(run.RepositoryRoot!, run.Branch!, baseBranch, $"{item.TicketId}: {item.Title}", Description(item));
        await eventLog.AppendAsync(new PullRequestOpened { RunId = run.RunId, Number = pr.Number, Url = pr.Url, Branch = run.Branch!, BaseBranch = baseBranch });
        return pr;
    }

    /// <summary>
    /// Merges the ticket's pull request on GitHub and records the ticket as done. The note records
    /// why, e.g. that the owner merged despite a failing check.
    /// </summary>
    public async Task MergeAsync(PlanItem item, string method, string decidedBy = "desktop", string? note = null)
    {
        var run = LatestFinishedRun(item);
        var number = item.PullRequestNumber ?? throw new InvalidOperationException($"{item.TicketId} has no pull request to merge.");
        // What was judged, not whatever is on the branch now. A round that committed nothing still has a head; a run
        // from before heads were kept falls back to the local branch (what its check and review saw). Without any of
        // them there is nothing to hold the merge to, and an unpinned merge is not done.
        var judged = run.Head ?? run.Commit ?? await _branchHead(run)
            ?? throw new InvalidOperationException(
                $"Galley cannot tell which commit of {item.TicketId} was checked and reviewed (its branch is not in the project folder any more), so it does not merge it. Merge the pull request on GitHub yourself, or send the ticket back for one more round.");
        var mergeCommit = await pullRequests.MergeAsync(run.RepositoryRoot!, number, method, judged);
        await GitChanges.FetchBaseAsync(run.RepositoryRoot!, run.BaseBranch); // the base just moved: the other tickets are compared with the new one
        await eventLog.AppendAsync(new TicketDecided
        {
            RunId = run.RunId, TicketId = item.TicketId, Decision = TicketDecision.Merged, DecidedBy = decidedBy,
            PullRequestNumber = number, MergeCommit = mergeCommit, Note = note,
        });
    }

    /// <summary>Drops the ticket: closes its pull request (if any) and records the decision. The branch is kept.</summary>
    public async Task DropAsync(PlanItem item, string? note, string decidedBy = "desktop")
    {
        var run = item.LatestRun ?? throw new InvalidOperationException($"{item.TicketId} has never run.");
        if (item.PullRequestNumber is { } number)
        {
            await pullRequests.CloseAsync(run.RepositoryRoot ?? run.WorkingDirectory, number,
                string.IsNullOrWhiteSpace(note) ? "Dropped in Galley." : $"Dropped in Galley: {note.Trim()}");
        }

        await eventLog.AppendAsync(new TicketDecided
        {
            RunId = run.RunId, TicketId = item.TicketId, Decision = TicketDecision.Dropped, DecidedBy = decidedBy,
            Note = note, PullRequestNumber = item.PullRequestNumber,
        });
    }

    /// <summary>Records that the work was sent back; the next round is started separately (galley run --continue).</summary>
    /// <param name="at">When the owner decided, if that was before now: the next round is started first, and recorded as sent back only once it did start.</param>
    public Task RecordSendBackAsync(PlanItem item, string? note, string decidedBy = "desktop", DateTimeOffset? at = null)
    {
        var run = item.LatestRun ?? throw new InvalidOperationException($"{item.TicketId} has never run.");
        return eventLog.AppendAsync(new TicketDecided
        {
            RunId = run.RunId, TicketId = item.TicketId, Decision = TicketDecision.SentBack, DecidedBy = decidedBy,
            Note = note, PullRequestNumber = item.PullRequestNumber, OccurredAt = at ?? DateTimeOffset.UtcNow,
        });
    }

    /// <summary>
    /// Reads the pull request's state from GitHub. A PR merged or closed on GitHub is recorded as the
    /// owner's decision, so the plan matches reality.
    /// </summary>
    public async Task<PullRequestStatus?> SyncAsync(PlanItem item)
    {
        if (item is not { PullRequestNumber: { } number, LatestRun: { RepositoryRoot: { } root } run, State: TicketState.InReview })
        {
            return null;
        }

        var status = await pullRequests.StatusAsync(root, number);
        if (status.IsMerged || status.IsClosed)
        {
            await eventLog.AppendAsync(new TicketDecided
            {
                RunId = run.RunId, TicketId = item.TicketId, DecidedBy = "github", PullRequestNumber = number,
                Decision = status.IsMerged ? TicketDecision.Merged : TicketDecision.Dropped,
                Note = status.IsMerged ? "Merged on GitHub." : "Pull request closed on GitHub.",
            });
        }

        return status;
    }

    /// <summary>
    /// The pull request description: what was asked (ticked where the reviewer found it met), the check,
    /// the reviewer's findings, what the agent reports, and what it cost.
    /// </summary>
    public static string Description(PlanItem item)
    {
        var run = item.LatestRun;
        var review = run?.Review is { Error: null } r ? r : null;
        var text = new StringBuilder();
        if (item.Intent.Count > 0)
        {
            text.AppendLine("## Intent").AppendLine();
            for (var i = 0; i < item.Intent.Count; i++)
            {
                var verdict = review?.Intent.ElementAtOrDefault(i);
                var tick = verdict?.Status == IntentStatus.Met ? "x" : " ";
                var judged = verdict is null ? "" : $" — _{verdict.Status.ToString().ToLowerInvariant()}: {verdict.Reason}_";
                text.AppendLine($"- [{tick}] {item.Intent[i]}{judged}");
            }

            text.AppendLine();
        }

        if (run?.Check is { } check)
        {
            text.AppendLine("## Check").AppendLine()
                .AppendLine($"`{check.Command}` {(check.Passed ? "passed" : "**failed**")} ({(check.DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} s)");
            if (!check.Passed && check.Output.Length > 0)
            {
                text.AppendLine().AppendLine("```").AppendLine(check.Output).AppendLine("```");
            }

            text.AppendLine();
        }

        if (run?.Review is { } reviewed)
        {
            text.AppendLine($"## Review ({reviewed.Model ?? reviewed.Agent})").AppendLine();
            if (reviewed.Error is not null)
            {
                text.AppendLine($"No review: {reviewed.Error}");
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(reviewed.Summary))
                {
                    text.AppendLine(reviewed.Summary);
                }

                if (reviewed.Findings.Count > 0)
                {
                    text.AppendLine();
                    foreach (var finding in reviewed.Findings)
                    {
                        text.AppendLine($"- {finding}");
                    }
                }

                if (reviewed.Notes.Count > 0)
                {
                    text.AppendLine().AppendLine("Notes (not blocking):");
                    foreach (var note in reviewed.Notes)
                    {
                        text.AppendLine($"- {note}");
                    }
                }
            }

            text.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(run?.Summary))
        {
            text.AppendLine("## Agent's report").AppendLine().AppendLine(run.Summary.Trim()).AppendLine();
        }

        text.AppendLine("## Run").AppendLine()
            .AppendLine($"- Runs: {item.RunCount} (latest: round {run?.Round ?? 1}, `{run?.RunId}`)")
            .AppendLine($"- Agent: {run?.Agent}{(run?.Model is null ? "" : $" ({run.Model})")}")
            .AppendLine($"- Cost: ${item.TotalCostUsd.ToString("0.000", CultureInfo.InvariantCulture)}")
            .AppendLine()
            .Append("_Opened by Galley._");
        return text.ToString().Replace("\r\n", "\n");
    }

    private static RunSummary LatestFinishedRun(PlanItem item) =>
        item.LatestRun is { Status: not RunStatus.Running, Branch: not null, RepositoryRoot: not null } run
            ? run
            : throw new InvalidOperationException($"{item.TicketId} has no finished run with a branch.");
}
