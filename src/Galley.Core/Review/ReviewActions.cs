using System.Globalization;
using System.Text;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Core.Review;

/// <summary>
/// The owner's decisions about a ticket's result, carried out through GitHub pull requests and
/// recorded in the event log. Merging is never automatic: every method here is called on the
/// owner's explicit action (or mirrors what the owner already did on GitHub).
/// </summary>
public sealed class ReviewActions(IEventLog eventLog, IPullRequests pullRequests)
{
    /// <summary>Pushes the ticket's branch and opens a pull request against the branch the run started from.</summary>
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

        var pushed = await pullRequests.PushAsync(run.RepositoryRoot!, run.Branch!);
        await eventLog.AppendAsync(new BranchPushed { RunId = run.RunId, Branch = run.Branch!, Commit = pushed });

        var pr = await pullRequests.OpenAsync(run.RepositoryRoot!, run.Branch!, baseBranch, $"{item.TicketId}: {item.Title}", Description(item));
        await eventLog.AppendAsync(new PullRequestOpened { RunId = run.RunId, Number = pr.Number, Url = pr.Url, Branch = run.Branch!, BaseBranch = baseBranch });
        return pr;
    }

    /// <summary>Merges the ticket's pull request on GitHub and records the ticket as done.</summary>
    public async Task MergeAsync(PlanItem item, string method, string decidedBy = "desktop")
    {
        var run = LatestFinishedRun(item);
        var number = item.PullRequestNumber ?? throw new InvalidOperationException($"{item.TicketId} has no pull request to merge.");
        var mergeCommit = await pullRequests.MergeAsync(run.RepositoryRoot!, number, method);
        await eventLog.AppendAsync(new TicketDecided
        {
            RunId = run.RunId, TicketId = item.TicketId, Decision = TicketDecision.Merged, DecidedBy = decidedBy,
            PullRequestNumber = number, MergeCommit = mergeCommit,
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
    public Task RecordSendBackAsync(PlanItem item, string? note, string decidedBy = "desktop")
    {
        var run = item.LatestRun ?? throw new InvalidOperationException($"{item.TicketId} has never run.");
        return eventLog.AppendAsync(new TicketDecided
        {
            RunId = run.RunId, TicketId = item.TicketId, Decision = TicketDecision.SentBack, DecidedBy = decidedBy,
            Note = note, PullRequestNumber = item.PullRequestNumber,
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

    /// <summary>The pull request description: what was asked, what the agent reports, and what it cost.</summary>
    public static string Description(PlanItem item)
    {
        var run = item.LatestRun;
        var text = new StringBuilder();
        if (item.Intent.Count > 0)
        {
            text.AppendLine("## Intent").AppendLine();
            foreach (var line in item.Intent)
            {
                text.AppendLine($"- [ ] {line}");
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
