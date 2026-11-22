using System.Runtime.CompilerServices;
using System.Text;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Review;
using Galley.Core.Tickets;

namespace Galley.Core.Runs;

/// <summary>Settings of one run that do not come from the ticket.</summary>
public sealed record RunSettings
{
    /// <summary>The project (a git repository) to work on. The agent works in a worktree of it, never in it directly.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Where the run's branch starts; null = the project's current HEAD.</summary>
    public string? BaseRef { get; init; }

    public string? Model { get; init; }

    /// <summary>Every run has a budget: exceeding it is never delegated to the agent.</summary>
    public required decimal MaxBudgetUsd { get; init; }

    /// <summary>Set when the owner sent earlier work back: the run continues on the same branch.</summary>
    public ContinueRun? Continue { get; init; }

    /// <summary>The project's protected paths (besides .galley/): changes to them are pointed out to the reviewer.</summary>
    public IReadOnlyList<string> Protected { get; init; } = [];

    /// <summary>The project's check command (e.g. "dotnet test"), run in the worktree after the agent finishes.</summary>
    public string? Check { get; init; }

    /// <summary>Model of the reviewer that judges the result against the Intent; null = no review.</summary>
    public string? ReviewModel { get; init; }

    /// <summary>Instructions to use instead of the worktree's .galley/instructions.md (evaluating a change of them).</summary>
    public string? InstructionsOverride { get; init; }

    /// <summary>Marks the run as part of an evaluation (see <see cref="RunStarted.EvaluationId"/>).</summary>
    public string? EvaluationId { get; init; }

    /// <summary>
    /// The longest the agent may work; then it is stopped, its changes committed, and the run failed.
    /// The hard limit for agents that report no cost (null = no limit).
    /// </summary>
    public TimeSpan? TimeLimit { get; init; }
}

/// <summary>A later round of a ticket: same worktree and branch, plus the owner's note.</summary>
public sealed record ContinueRun
{
    public required string PreviousRunId { get; init; }
    public required RunWorkspace Workspace { get; init; }
    public required int Round { get; init; }
    public string? Note { get; init; }

    /// <summary>Merge the latest base branch into the run's branch first (to resolve PR conflicts).</summary>
    public bool MergeBaseBranch { get; init; }

    /// <summary>Push the new commits when done (the branch already has a pull request).</summary>
    public bool PushWhenDone { get; init; }

    /// <summary>What the check and the reviewer said about the previous round, passed on to the agent.</summary>
    public CheckFinished? PreviousCheck { get; init; }

    public ReviewFinished? PreviousReview { get; init; }
}

/// <summary>
/// Runs an agent on a ticket in its own worktree: records every event in the log first, then
/// hands it on (e.g. to the terminal), so whatever is shown is exactly what is stored.
/// When the agent stops, every change is committed on the run's branch, so nothing is lost.
/// A completed run is then checked: the project's check command, then a read-only reviewer.
/// </summary>
public sealed class RunCoordinator(
    IEventLog eventLog,
    IAgentAdapter adapter,
    IRunWorkspaces workspaces,
    string galleyHome,
    TimeSpan? stopPollInterval = null,
    IPullRequests? pullRequests = null,
    ICheckRunner? checks = null,
    IAgentAdapter? reviewer = null)
{
    private readonly IAgentAdapter _reviewer = reviewer ?? adapter;
    private readonly TimeSpan _stopPollInterval = stopPollInterval ?? TimeSpan.FromSeconds(1);
    private readonly ICheckRunner _checks = checks ?? new ShellCheckRunner();

    /// <summary>What is known about a run while it goes on, for ending it properly if something unforeseen happens.</summary>
    private sealed class Progress
    {
        public string? RunId;
        public RunWorkspace? Workspace;
        public bool Finished;
    }

    /// <summary>
    /// Runs the ticket. Nothing escapes as an exception once the run has started: a failure nobody foresaw (an
    /// I/O error, a bug) still commits the agent's work and ends the run in the log as failed, so a run is
    /// never left "running" for ever with its changes uncommitted.
    /// </summary>
    public async IAsyncEnumerable<StoredEvent> RunAsync(
        Ticket ticket,
        RunSettings settings,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var progress = new Progress();
        await using var steps = RunStepsAsync(ticket, settings, progress, cancellationToken).GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            StoredEvent? next = null;
            Exception? failure = null;
            try
            {
                if (!await steps.MoveNextAsync())
                {
                    yield break;
                }

                next = steps.Current;
            }
            catch (Exception e) when (progress is { RunId: not null, Finished: false })
            {
                failure = e;
            }

            if (failure is not null)
            {
                foreach (var ending in await EndAfterFailureAsync(ticket, settings, progress, failure))
                {
                    yield return ending;
                }

                yield break;
            }

            progress.Finished |= next!.Event is RunFinished;
            yield return next;
        }
    }

    private async Task<List<StoredEvent>> EndAfterFailureAsync(Ticket ticket, RunSettings settings, Progress progress, Exception failure)
    {
        var events = new List<StoredEvent>();
        var runId = progress.RunId!;
        var error = $"Galley hit an unexpected error ({failure.GetType().Name}): {failure.Message}";
        if (progress.Workspace is { } workspace)
        {
            try
            {
                if (await workspaces.CommitAllAsync(workspace, CommitMessage(ticket, runId, RunOutcome.Failed, settings.Continue), CancellationToken.None) is { } commit)
                {
                    events.Add(await RecordAsync(new ChangesCommitted
                    {
                        RunId = runId, Branch = workspace.Branch, Commit = commit.Commit,
                        FilesChanged = commit.FilesChanged, Insertions = commit.Insertions, Deletions = commit.Deletions,
                    }));
                    error += " The work so far is committed.";
                }
            }
            catch (Exception e)
            {
                error += $" The work could not be committed either ({e.Message}); it is still in the worktree {workspace.Path}.";
            }
        }

        events.Add(await RecordAsync(new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = error }));
        return events;
    }

    private async IAsyncEnumerable<StoredEvent> RunStepsAsync(
        Ticket ticket,
        RunSettings settings,
        Progress progress,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var runId = NewRunId(ticket.Id);
        var resume = settings.Continue;

        var started = await RecordAsync(new RunStarted
        {
            RunId = runId,
            TicketId = ticket.Id,
            TicketTitle = ticket.Title,
            Agent = adapter.Name,
            Model = settings.Model,
            WorkingDirectory = settings.WorkingDirectory,
            HostProcessId = Environment.ProcessId,
            Round = resume?.Round ?? 1,
            ContinuesRunId = resume?.PreviousRunId,
            EvaluationId = settings.EvaluationId,
            BudgetUsd = DailyBudget.Planned(settings.MaxBudgetUsd, adapter.Name, settings.ReviewModel is null ? null : (reviewer ?? adapter).Name) is > 0 and var planned ? planned : null,
        });
        progress.RunId = runId;
        yield return started;

        var (workspace, workspaceError) = resume is null
            ? await TryCreateWorkspaceAsync(runId, settings)
            : Directory.Exists(resume.Workspace.Path)
                ? (resume.Workspace, null)
                : (null, $"The worktree of run {resume.PreviousRunId} is gone: {resume.Workspace.Path}");
        if (workspace is null)
        {
            yield return await RecordAsync(new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = workspaceError });
            yield break;
        }

        progress.Workspace = workspace;
        var (instructions, instructionsVersion) = settings.InstructionsOverride is { } overridden
            ? (overridden, ProjectInstructions.VersionOf(overridden))
            : ProjectInstructions.Read(workspace.Path);
        yield return await RecordAsync(new WorktreeCreated
        {
            InstructionsVersion = instructionsVersion,
            RunId = runId,
            RepositoryRoot = workspace.RepositoryRoot,
            Path = workspace.Path,
            Branch = workspace.Branch,
            BaseRef = workspace.BaseRef,
            BaseCommit = workspace.BaseCommit,
            BaseBranch = workspace.BaseBranch,
            Reused = resume is not null,
        });

        IReadOnlyList<string> conflicts = [];
        if (resume is { MergeBaseBranch: true } && workspace.BaseBranch is { } baseBranch)
        {
            string? mergeError = null;
            try
            {
                conflicts = await workspaces.MergeBaseBranchAsync(workspace, baseBranch, CancellationToken.None);
            }
            catch (GitException e)
            {
                mergeError = e.Message;
            }

            if (mergeError is not null)
            {
                yield return await RecordAsync(new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = mergeError });
                yield break;
            }

            yield return await RecordAsync(new BaseBranchMerged { RunId = runId, BaseBranch = baseBranch, Conflicts = conflicts });
        }

        // The run stops when the caller cancels or when a stop_requested event for it appears in the log.
        using var timeLimit = new CancellationTokenSource();
        if (settings.TimeLimit is { } limit)
        {
            timeLimit.CancelAfter(limit);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLimit.Token);
        using var watcherDone = new CancellationTokenSource();
        var watcher = WatchForStopRequestAsync(runId, started.Sequence, stop, watcherDone.Token);
        try
        {
            var request = new AgentRunRequest
            {
                RunId = runId,
                Prompt = BuildPrompt(ticket, resume, conflicts, settings.Check, instructions),
                WorkingDirectory = workspace.Path,
                Model = settings.Model,
                MaxBudgetUsd = settings.MaxBudgetUsd,
                NativeLogPath = Path.Combine(galleyHome, "runs", runId, "native.ndjson"),
            };

            RunFinished? finished = null;
            decimal authorCost = 0;
            await foreach (var @event in adapter.RunAsync(request, stop.Token).WithCancellation(CancellationToken.None))
            {
                if (@event is RunFinished f)
                {
                    finished = f; // held back: the run is finished only after its changes are committed
                    continue;
                }

                if (@event is UsageReported { CostUsd: { } cost })
                {
                    authorCost = cost;
                }

                // Recording is not cancellable: once the agent produced an event, it belongs in the log.
                yield return await RecordAsync(@event);
            }

            finished ??= new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = "The agent ended without reporting a result." };
            if (timeLimit.IsCancellationRequested && finished.Outcome == RunOutcome.Stopped && !cancellationToken.IsCancellationRequested)
            {
                finished = finished with
                {
                    Outcome = RunOutcome.Failed,
                    Error = $"Stopped at the time limit ({settings.TimeLimit!.Value.TotalMinutes:0} min); the work so far is committed.",
                };
            }

            // The time limit is for the agent: from here on only a stop request can interrupt (the check has its own timeout).
            var agentStopped = stop.IsCancellationRequested;
            timeLimit.CancelAfter(Timeout.InfiniteTimeSpan);

            CommitInfo? commit = null;
            string? commitError = null;
            try
            {
                commit = await workspaces.CommitAllAsync(workspace, CommitMessage(ticket, runId, finished.Outcome, resume), CancellationToken.None);
            }
            catch (GitException e)
            {
                commitError = e.Message;
            }

            if (commit is not null)
            {
                yield return await RecordAsync(new ChangesCommitted
                {
                    RunId = runId,
                    Branch = workspace.Branch,
                    Commit = commit.Commit,
                    FilesChanged = commit.FilesChanged,
                    Insertions = commit.Insertions,
                    Deletions = commit.Deletions,
                });
            }

            if (commitError is not null)
            {
                finished = finished with
                {
                    Outcome = finished.Outcome == RunOutcome.Completed ? RunOutcome.Failed : finished.Outcome,
                    Error = Join(finished.Error, $"could not commit the changes: {commitError}"),
                };
            }

            // A branch with an open pull request gets the new round pushed, so the PR shows it.
            if (commit is not null && resume is { PushWhenDone: true } && pullRequests is not null)
            {
                string? pushed = null, pushError = null;
                try
                {
                    pushed = await pullRequests.PushAsync(workspace.RepositoryRoot, workspace.Branch);
                }
                catch (GitException e)
                {
                    pushError = e.Message;
                }

                if (pushed is not null)
                {
                    yield return await RecordAsync(new BranchPushed { RunId = runId, Branch = workspace.Branch, Commit = pushed });
                }
                else
                {
                    finished = finished with { Error = Join(finished.Error, $"could not push to the pull request: {pushError}") };
                }
            }

            // Checks only make sense for work the agent finished; an agent that was stopped skips them.
            if (finished.Outcome == RunOutcome.Completed && !agentStopped)
            {
                CheckFinished? check = null;
                var notDone = "";
                if (!string.IsNullOrWhiteSpace(settings.Check))
                {
                    try
                    {
                        check = await _checks.RunAsync(runId, settings.Check.Trim(), workspace.Path, stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // stopped while the check ran: recorded just below
                    }

                    // A check that was cut short is a failed check: a missing result must never look like a pass.
                    if (check is null || stop.IsCancellationRequested)
                    {
                        check = new CheckFinished { RunId = runId, Command = settings.Check.Trim(), Passed = false, Output = "The check was interrupted before it finished: the run was stopped." };
                        notDone = "checked";
                    }

                    yield return await RecordAsync(check);
                }

                if (settings.ReviewModel is { } reviewModel)
                {
                    var review = stop.IsCancellationRequested ? null
                        : await ReviewAsync(runId, ticket, workspace, reviewModel, settings.MaxBudgetUsd - authorCost, check, instructions, settings.Protected, stop.Token);
                    if (stop.IsCancellationRequested)
                    {
                        notDone = notDone.Length > 0 ? "checked or reviewed" : "reviewed"; // an interrupted review is no review
                    }
                    else if (review is not null)
                    {
                        yield return await RecordAsync(review);
                    }
                }

                if (notDone.Length > 0)
                {
                    finished = finished with
                    {
                        Outcome = RunOutcome.Stopped,
                        Error = Join(finished.Error, $"Stopped after the agent finished: the work is committed but was not {notDone}."),
                    };
                }
            }

            await watcherDone.CancelAsync();
            await watcher;

            yield return await RecordAsync(finished with { OccurredAt = DateTimeOffset.UtcNow });
        }
        finally
        {
            // Also covers a consumer that stops iterating early: the watcher must not outlive the run.
            await watcherDone.CancelAsync();
        }
    }

    public static string BuildPrompt(
        Ticket ticket, ContinueRun? resume = null, IReadOnlyList<string>? conflicts = null, string? check = null, string? instructions = null)
    {
        var prompt = new StringBuilder()
            .AppendLine($"You are working on ticket {ticket.Id}: {ticket.Title}")
            .AppendLine()
            .AppendLine(ticket.Body);

        if (!string.IsNullOrWhiteSpace(instructions))
        {
            prompt.AppendLine()
                .AppendLine($"The project's instructions for agents (from {ProjectInstructions.RelativePath}, given here in full; no need to open the file); follow them:")
                .AppendLine(instructions.Trim());
        }

        if (resume is not null)
        {
            prompt.AppendLine()
                .AppendLine($"This is round {resume.Round}. Your earlier work on this ticket is already committed on this branch (see git log).")
                .AppendLine("The owner reviewed it and sent it back.");
            if (!string.IsNullOrWhiteSpace(resume.Note))
            {
                prompt.AppendLine("The owner's note:").AppendLine(resume.Note.Trim());
            }

            if (resume.PreviousCheck is { Passed: false } failed)
            {
                prompt.AppendLine()
                    .AppendLine($"The project's check `{failed.Command}` failed after the previous round. Its last output lines:")
                    .AppendLine("```").AppendLine(failed.Output).AppendLine("```");
            }

            if (resume.PreviousReview is { Error: null } review)
            {
                var open = review.Intent.Where(v => v.Status != IntentStatus.Met).ToList();
                if (open.Count > 0 || review.Findings.Count > 0)
                {
                    prompt.AppendLine().AppendLine("A reviewer checked the previous round:");
                    foreach (var verdict in open)
                    {
                        prompt.AppendLine($"- Intent \"{verdict.Line}\": {verdict.Status.ToString().ToLowerInvariant()}. {verdict.Reason}".TrimEnd());
                    }

                    foreach (var finding in review.Findings)
                    {
                        prompt.AppendLine($"- {finding}");
                    }
                }
            }
        }

        if (conflicts is { Count: > 0 })
        {
            prompt.AppendLine()
                .AppendLine("The latest base branch was merged into this branch and these files have merge conflicts:")
                .AppendLine(string.Join("\n", conflicts.Select(c => "- " + c)))
                .AppendLine("Resolve every conflict (remove all conflict markers) so that both the base branch's changes and this ticket's work are kept.");
        }

        if (ticket.Intent.Count > 0)
        {
            prompt.AppendLine()
                .AppendLine("The work is done only when every Intent line above is met.")
                .AppendLine("When you finish, list each Intent line and say whether it is met, partly met or missed, and how you checked it.");
        }

        if (!string.IsNullOrWhiteSpace(check))
        {
            prompt.AppendLine()
                .AppendLine($"When you finish, Galley runs the project's check `{check.Trim()}`; the work is accepted only if it passes.");
        }

        prompt.AppendLine()
            .AppendLine("Do not commit: Galley commits your changes on this run's branch when you finish.");

        return prompt.ToString().TrimEnd();
    }

    /// <summary>
    /// Runs the reviewer: the same kind of agent, on another model, read-only, answering in a fixed JSON
    /// shape. Its own messages are not recorded; only its verdict is. It spends what is left of the run's
    /// budget, never more. Returns null when there is nothing to review or the run was stopped.
    /// </summary>
    private async Task<ReviewFinished?> ReviewAsync(
        string runId, Ticket ticket, RunWorkspace workspace, string model, decimal budget, CheckFinished? check, string? instructions, IReadOnlyList<string> protectedPaths, CancellationToken stop)
    {
        if (budget < IntentReview.MinBudgetUsd)
        {
            return IntentReview.Failed(runId, _reviewer.Name, model, null,
                $"Skipped: only ${Math.Max(budget, 0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} of the run's budget was left for the review.");
        }

        string diff;
        try
        {
            diff = await workspaces.DiffAsync(workspace, CancellationToken.None);
        }
        catch (GitException e)
        {
            return IntentReview.Failed(runId, _reviewer.Name, model, null, $"Could not read the changes: {e.Message}");
        }

        if (diff.Trim().Length == 0)
        {
            return null;
        }

        var request = new AgentRunRequest
        {
            RunId = runId,
            Prompt = IntentReview.BuildPrompt(ticket, diff, check, instructions, ProtectedPaths.Changed(ProtectedPaths.FilesInDiff(diff), protectedPaths)),
            WorkingDirectory = workspace.Path,
            Model = model,
            MaxBudgetUsd = budget,
            NativeLogPath = Path.Combine(galleyHome, "runs", runId, "review.ndjson"),
            ReadOnly = true,
            OutputSchema = IntentReview.Schema,
        };

        RunFinished? end = null;
        decimal? cost = null;
        var actualModel = model;
        await foreach (var @event in _reviewer.RunAsync(request, stop).WithCancellation(CancellationToken.None))
        {
            switch (@event)
            {
                case AgentSessionStarted { Model: { } m }: actualModel = m; break;
                case UsageReported u: cost = u.CostUsd; break;
                case RunFinished f: end = f; break;
            }
        }

        if (stop.IsCancellationRequested)
        {
            return null;
        }

        return end is { Outcome: RunOutcome.Completed, Summary: { Length: > 0 } json }
            ? IntentReview.Parse(runId, _reviewer.Name, actualModel, ticket.Intent, json, cost)
            : IntentReview.Failed(runId, _reviewer.Name, actualModel, cost, end?.Error ?? "The reviewer ended without an answer.");
    }

    private async Task WatchForStopRequestAsync(string runId, long afterSequence, CancellationTokenSource stop, CancellationToken done)
    {
        try
        {
            while (!done.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                await Task.Delay(_stopPollInterval, done);
                await foreach (var stored in eventLog.ReadRunAsync(runId, afterSequence, done))
                {
                    afterSequence = stored.Sequence;
                    if (stored.Event is StopRequested)
                    {
                        await stop.CancelAsync();
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended
        }
    }

    private async Task<(RunWorkspace? Workspace, string? Error)> TryCreateWorkspaceAsync(string runId, RunSettings settings)
    {
        try
        {
            return (await workspaces.CreateAsync(runId, settings.WorkingDirectory, settings.BaseRef, CancellationToken.None), null);
        }
        catch (GitException e)
        {
            return (null, e.Message);
        }
    }

    private static string CommitMessage(Ticket ticket, string runId, RunOutcome outcome, ContinueRun? resume) =>
        $"{ticket.Id}: {ticket.Title}{(resume is null ? "" : $" (round {resume.Round})")}\n\n" +
        $"Galley-Run: {runId}\nGalley-Outcome: {outcome.ToString().ToLowerInvariant()}";

    private static string Join(string? first, string second) => first is null ? second : first + "; " + second;

    private static string NewRunId(string ticketId) =>
        $"{ticketId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    private async Task<StoredEvent> RecordAsync(RunEvent @event) =>
        new(await eventLog.AppendAsync(@event, CancellationToken.None), @event);
}
