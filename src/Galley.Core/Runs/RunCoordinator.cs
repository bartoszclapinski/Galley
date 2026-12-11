using System.Runtime.CompilerServices;
using System.Text;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Review;
using Galley.Core.Skills;
using Galley.Core.Tickets;

namespace Galley.Core.Runs;

/// <summary>Settings of one run that do not come from the ticket.</summary>
public sealed record RunSettings
{
    /// <summary>The project (a git repository) to work on. The agent works in a worktree of it, never in it directly.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Where the run's branch starts; null = the project's current HEAD.</summary>
    public string? BaseRef { get; init; }

    /// <summary>The name the owner gave the run's branch; null = a name from <see cref="BranchPattern"/>.</summary>
    public string? Branch { get; init; }

    /// <summary>The project's pattern for branch names (see <see cref="BranchNames"/>); null = the default.</summary>
    public string? BranchPattern { get; init; }

    public string? Model { get; init; }

    /// <summary>
    /// What the run may spend, in USD; null = no limit (the owner set neither a budget for the run nor a daily
    /// one). A budget that is set is never exceeded and never changed by the agent.
    /// </summary>
    public decimal? MaxBudgetUsd { get; init; }

    /// <summary>
    /// The owner gave no amount of its own ("0"): the run may use what was left of the day when it started
    /// (<see cref="MaxBudgetUsd"/>, or nothing to hold it when there is no daily budget either), but it does not
    /// hold that sum back from other work, as a run with its own budget does. Several such runs at once could
    /// together go past the day's budget; that is the owner's call.
    /// </summary>
    public bool OpenBudget { get; init; }

    /// <summary>
    /// Asked every few seconds while the agent works: a sentence saying why the run must pause now (the owner
    /// lowered the day's budget below what the run was started under), or null to go on.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? PauseCheck { get; init; }

    /// <summary>Set when the owner sent earlier work back: the run continues on the same branch.</summary>
    public ContinueRun? Continue { get; init; }

    /// <summary>The project's protected paths (besides .galley/): changes to them are pointed out to the reviewer.</summary>
    public IReadOnlyList<string> Protected { get; init; } = [];

    /// <summary>The project's check command (e.g. "dotnet test"), run in the worktree after the agent finishes.</summary>
    public string? Check { get; init; }

    /// <summary>The project's setup command (e.g. "npm ci"), run in a new worktree before the agent starts.</summary>
    public string? Setup { get; init; }

    /// <summary>Model of the reviewer that judges the result against the Intent; null = no review.</summary>
    public string? ReviewModel { get; init; }

    /// <summary>Instructions to use instead of the worktree's .galley/instructions.md (evaluating a change of them).</summary>
    public string? InstructionsOverride { get; init; }

    /// <summary>The agent profile the run is started with; its instruction goes into the prompt.</summary>
    public Projects.AgentProfile? Profile { get; init; }

    /// <summary>The profile's skills: copied into the worktree while the agent works.</summary>
    public IReadOnlyList<Skill> Skills { get; init; } = [];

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

    /// <summary>The reviews of all earlier rounds on this branch, oldest first: the reviewer of this round builds on them.</summary>
    public IReadOnlyList<ReviewFinished> EarlierReviews { get; init; } = [];

    /// <summary>Where the previous round ended (its commit), so the reviewer can be shown what this round changed.</summary>
    public string? PreviousCommit { get; init; }

    /// <summary>Findings of earlier reviews on this branch the owner dismissed: not passed to the agent, not raised again by the reviewer.</summary>
    public IReadOnlyList<string> DismissedFindings { get; init; } = [];

    /// <summary>
    /// The previous run was paused by a limit and the owner resumed it: the same piece of work goes on (the same
    /// round, not a send back), in the agent's own session when <see cref="SessionId"/> is known.
    /// </summary>
    public bool Resume { get; init; }

    public string? SessionId { get; init; }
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
        public bool HasSkills;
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
                if (progress.HasSkills)
                {
                    RunSkills.Remove(workspace.Path);
                }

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
            Profile = settings.Profile?.Name,
            BudgetUsd = !settings.OpenBudget && DailyBudget.Planned(settings.MaxBudgetUsd, adapter.Name, settings.ReviewModel is null ? null : (reviewer ?? adapter).Name) is > 0 and var planned ? planned : null,
        });
        progress.RunId = runId;
        yield return started;

        var (workspace, workspaceError) = resume is null
            ? await TryCreateWorkspaceAsync(runId, settings, ticket)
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
        // Put in before anything else happens in the worktree. A copy that fails ends the run as failed.
        IReadOnlyList<SkillGiven> skills = [];
        string? skillsError = null;
        try
        {
            skills = RunSkills.Put(workspace.Path, settings.Skills);
            progress.HasSkills = skills.Count > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            skillsError = $"The profile's skills could not be put in the worktree: {e.Message}";
        }

        yield return await RecordAsync(new WorktreeCreated
        {
            Skills = skills,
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

        if (skillsError is not null)
        {
            yield return await RecordAsync(new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = skillsError });
            yield break;
        }

        // A new worktree is a bare checkout: the project's setup makes it buildable before the agent starts, and a
        // setup that fails or leaves files git would commit ends the run before the agent costs anything.
        if (resume is null && !string.IsNullOrWhiteSpace(settings.Setup))
        {
            var command = settings.Setup.Trim();
            CheckFinished ran;
            try
            {
                ran = await _checks.RunAsync(runId, command, workspace.Path, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                ran = new CheckFinished { RunId = runId, Command = command, Passed = false, Output = "Stopped before the setup finished." };
            }

            yield return await RecordAsync(new SetupFinished
            {
                RunId = runId, Command = command, Passed = ran.Passed, ExitCode = ran.ExitCode, TimedOut = ran.TimedOut, DurationMs = ran.DurationMs, Output = ran.Output,
            });
            var problem = !ran.Passed ? $"The project's setup `{command}` failed, so the agent was not started."
                : await SetupLeftoversAsync(workspace.Path) is { Length: > 0 } leftovers
                    ? $"The project's setup `{command}` left files git does not ignore ({leftovers}), so the agent was not started: its commit would include them. Add them to .gitignore."
                    : null;
            if (problem is not null)
            {
                if (progress.HasSkills)
                {
                    RunSkills.Remove(workspace.Path);
                }

                yield return await RecordAsync(new RunFinished { RunId = runId, Outcome = cancellationToken.IsCancellationRequested ? RunOutcome.Stopped : RunOutcome.Failed, Error = problem });
                yield break;
            }
        }

        // A later round starts in a worktree an agent has written to. If a run before it ended without tidying up (a
        // crash), tool settings an agent left there would now apply to this agent: they are put back first.
        if (resume is not null)
        {
            try
            {
                await workspaces.RevertToolSettingsAsync(workspace);
            }
            catch (GitException)
            {
                // the same is tried again when this round ends, and reported there
            }
        }

        // Where the branch stands before this round touches it: a clean merge of the base moves it without Galley committing anything.
        var headBefore = resume is null ? null : await workspaces.HeadAsync(workspace);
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
                if (progress.HasSkills)
                {
                    RunSkills.Remove(workspace.Path);
                }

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

        using var budgetPause = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLimit.Token, budgetPause.Token);
        using var watcherDone = new CancellationTokenSource();
        var watcher = WatchForStopRequestAsync(runId, started.Sequence, stop, watcherDone.Token);
        var pauseWatcher = WatchForPauseAsync(settings.PauseCheck, budgetPause, watcherDone.Token);
        try
        {
            var request = new AgentRunRequest
            {
                RunId = runId,
                Prompt = BuildPrompt(ticket, resume, conflicts, settings.Check, instructions, ProjectMap.Read(workspace.RepositoryRoot), settings.Profile?.Instruction, settings.Skills, settings.Setup),
                WorkingDirectory = workspace.Path,
                Model = settings.Model,
                MaxBudgetUsd = settings.MaxBudgetUsd,
                ResumeSessionId = resume is { Resume: true } ? resume.SessionId : null,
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
                // A limit of the owner's, not a failure: the work is kept and can go on when he resumes it.
                finished = finished with
                {
                    Paused = PauseReasons.TimeLimit,
                    Error = $"Paused at the time limit ({settings.TimeLimit!.Value.TotalMinutes:0} min); the work so far is committed.",
                };
            }

            if (budgetPause.IsCancellationRequested && finished.Outcome == RunOutcome.Stopped && !cancellationToken.IsCancellationRequested)
            {
                finished = finished with
                {
                    Paused = PauseReasons.DailyBudget,
                    Error = $"Paused: {await pauseWatcher} The work so far is committed.",
                };
            }

            if (finished.Paused == PauseReasons.Budget)
            {
                var amount = settings.MaxBudgetUsd is { } usd ? " ($" + usd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ")" : "";
                finished = finished with
                {
                    Outcome = RunOutcome.Stopped,
                    Paused = settings.OpenBudget ? PauseReasons.DailyBudget : PauseReasons.RunBudget,
                    Error = settings.OpenBudget
                        ? $"Paused: what was left of today's budget{amount} is used up; the work so far is committed."
                        : $"Paused: the run's budget{amount} is used up; the work so far is committed.",
                };
            }

            // The time limit is for the agent: from here on only a stop request can interrupt (the check has its own timeout).
            var agentStopped = stop.IsCancellationRequested;
            timeLimit.CancelAfter(Timeout.InfiniteTimeSpan);

            if (progress.HasSkills)
            {
                RunSkills.Remove(workspace.Path); // before the commit, the check and the review: they are no part of the work
            }

            // Before the commit, the check and the review: an agent does not get to say what agents may do.
            try
            {
                if (await workspaces.RevertToolSettingsAsync(workspace) is { Count: > 0 } putBack)
                {
                    finished = finished with { Error = Join(finished.Error, ToolSettings.Note(putBack)) };
                }
            }
            catch (GitException e)
            {
                finished = finished with
                {
                    Outcome = finished.Outcome == RunOutcome.Completed ? RunOutcome.Failed : finished.Outcome,
                    Error = Join(finished.Error, e.Message),
                };
            }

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

            // What the check and the reviewer are about to look at, also when Galley committed nothing: a merge is held to it.
            var head = commit?.Commit ?? await workspaces.HeadAsync(workspace);
            if (commit is null && head is not null)
            {
                yield return await RecordAsync(new BranchHeadRecorded { RunId = runId, Branch = workspace.Branch, Commit = head });
            }

            // A branch with an open pull request gets the new round pushed, so the PR shows it: what Galley committed,
            // and equally a merge of the base that git committed by itself.
            var moved = commit is not null || head is not null && headBefore is not null && head != headBefore;
            if (moved && resume is { PushWhenDone: true } && pullRequests is not null)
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

            // The stop (the owner's, a limit's) came in the moment the agent ended: its work is complete, but nothing
            // after it may run. A run that was neither checked nor reviewed must not look like one that had nothing to check.
            if (finished.Outcome == RunOutcome.Completed && agentStopped && (!string.IsNullOrWhiteSpace(settings.Check) || settings.ReviewModel is not null))
            {
                finished = finished with
                {
                    Outcome = RunOutcome.Stopped,
                    Error = Join(finished.Error, "Stopped after the agent finished: the work is committed but was not checked or reviewed."),
                };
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
                        : await ReviewAsync(runId, ticket, workspace, reviewModel, settings.MaxBudgetUsd - authorCost, check, instructions, settings.Protected, finished.Summary, stop.Token,
                            resume is { EarlierReviews.Count: > 0 } ? new EarlierRounds(resume.Round, resume.EarlierReviews, resume.Note, resume.PreviousCommit) { Dismissed = resume.DismissedFindings } : null);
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
            await pauseWatcher;

            yield return await RecordAsync(finished with { OccurredAt = DateTimeOffset.UtcNow });
        }
        finally
        {
            // Also covers a consumer that stops iterating early: the watcher must not outlive the run.
            await watcherDone.CancelAsync();
        }
    }

    /// <summary>What the setup left that git would commit (a few paths), or empty.</summary>
    private static async Task<string> SetupLeftoversAsync(string worktree)
    {
        try
        {
            var status = await GitCli.RunAsync(worktree, "status", "--porcelain", "--untracked-files=normal");
            var paths = status.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Length > 3 ? l[3..] : l).ToList();
            return paths.Count == 0 ? "" : string.Join(", ", paths.Take(5)) + (paths.Count > 5 ? $" and {paths.Count - 5} more" : "");
        }
        catch (GitException e)
        {
            return $"git status failed: {e.Message}";
        }
    }

    public static string BuildPrompt(
        Ticket ticket, ContinueRun? resume = null, IReadOnlyList<string>? conflicts = null, string? check = null, string? instructions = null, string? map = null, string? profileInstruction = null,
        IReadOnlyList<Skill>? skills = null, string? setup = null)
    {
        var prompt = new StringBuilder()
            .AppendLine($"You are working on ticket {ticket.Id}: {ticket.Title}")
            .AppendLine()
            .AppendLine(ticket.Body);

        ProjectMap.AppendTo(prompt, map);

        if (!string.IsNullOrWhiteSpace(instructions))
        {
            prompt.AppendLine()
                .AppendLine($"The project's instructions for agents (from {ProjectInstructions.RelativePath}, given here in full; no need to open the file); follow them:")
                .AppendLine(instructions.Trim());
        }

        if (!string.IsNullOrWhiteSpace(profileInstruction))
        {
            prompt.AppendLine()
                .AppendLine("The owner's instructions for how you work on this ticket (where they differ from the project's, the project's hold):")
                .AppendLine(profileInstruction.Trim());
        }

        RunSkills.AppendTo(prompt, skills ?? []);

        if (resume is { Resume: true })
        {
            prompt.AppendLine()
                .AppendLine("You were working on this ticket and were paused by a limit (time or budget), not because of anything you did.")
                .AppendLine("Everything you had changed until then is committed on this branch (see git log and the files). Go on from")
                .AppendLine("where you stopped and finish the ticket; do not start over.");
        }
        else if (resume is not null)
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
                var findings = review.Findings.Where(f => !resume.DismissedFindings.Contains(f)).ToList(); // the owner dismissed the others
                if (open.Count > 0 || findings.Count > 0)
                {
                    prompt.AppendLine().AppendLine("A reviewer checked the previous round:");
                    foreach (var verdict in open)
                    {
                        prompt.AppendLine($"- Intent \"{verdict.Line}\": {verdict.Status.ToString().ToLowerInvariant()}. {verdict.Reason}".TrimEnd());
                    }

                    foreach (var finding in findings)
                    {
                        prompt.AppendLine($"- {finding}");
                    }

                    // Every extra change is new ground for the next review: a round that tidies in passing never ends.
                    prompt.AppendLine("Fix these and what the owner's note asks for, nothing else: do not rework, rename or tidy code the list does not mention.");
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

        if (!string.IsNullOrWhiteSpace(setup))
        {
            prompt.AppendLine()
                .AppendLine($"Galley ran the project's setup `{setup.Trim()}` in this worktree before you started: its dependencies are in place, so you can build and test.");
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
    /// budget, never more (a run without a budget gives it none either). Returns null when there is nothing to review or the run was stopped.
    /// </summary>
    /// <summary>
    /// Reviews a finished run again, with a budget of its own, and records the result as that run's review.
    /// For a run whose review did not happen (cut off by the budget, failed, or off). Returns null when the
    /// run changed nothing or the review was stopped.
    /// </summary>
    /// <param name="earlier">What was said about the rounds before this run's, for a run of a later round.</param>
    public async Task<ReviewFinished?> ReviewAgainAsync(
        RunSummary run, Ticket ticket, string model, decimal? budget, IReadOnlyList<string> protectedPaths, CancellationToken stop = default, EarlierRounds? earlier = null)
    {
        if (run is not { RepositoryRoot: { } root, WorktreePath: { } path, Branch: { } branch, BaseRef: { } baseRef, BaseCommit: { } baseCommit } || !Directory.Exists(path))
        {
            throw new InvalidOperationException($"The worktree of run {run.RunId} is gone, so its work cannot be reviewed again.");
        }

        var workspace = new RunWorkspace(root, path, branch, baseRef, baseCommit, run.BaseBranch);
        await workspaces.RevertToolSettingsAsync(workspace); // the reviewer works in a folder an agent wrote to
        var (instructions, _) = ProjectInstructions.Read(workspace.Path);
        var review = await ReviewAsync(run.RunId, ticket, workspace, model, budget, run.Check, instructions, protectedPaths, run.Summary, stop, earlier);
        if (review is not null)
        {
            await RecordAsync(review);
        }

        return review;
    }

    private async Task<ReviewFinished?> ReviewAsync(
        string runId, Ticket ticket, RunWorkspace workspace, string model, decimal? budget, CheckFinished? check, string? instructions, IReadOnlyList<string> protectedPaths, string? report,
        CancellationToken stop, EarlierRounds? earlier = null)
    {
        if (budget is < IntentReview.MinBudgetUsd and var left)
        {
            return IntentReview.Failed(runId, _reviewer.Name, model, null,
                $"Skipped: only ${Math.Max(left, 0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} of the run's budget was left for the review.");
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

        if (earlier is { PreviousCommit: { } since })
        {
            try
            {
                earlier = earlier with { DiffSince = await workspaces.DiffSinceAsync(workspace, since, CancellationToken.None) };
            }
            catch (GitException)
            {
                // the commit is gone (a rewritten branch): the round is reviewed from the whole diff
            }
        }

        var request = new AgentRunRequest
        {
            RunId = runId,
            Prompt = IntentReview.BuildPrompt(ticket, diff, check, instructions, ProtectedPaths.Changed(ProtectedPaths.FilesInDiff(diff), protectedPaths), earlier,
                ProjectMap.Read(workspace.RepositoryRoot), report),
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
        while (!done.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            try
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
            catch (OperationCanceledException)
            {
                return; // the run ended
            }
            catch (Exception)
            {
                // The log could not be read this time (busy, locked): the next poll tries again. A watcher that
                // gave up would leave Stop without effect for the rest of the run, and one that failed would
                // turn a finished run into a failed one.
            }
        }
    }

    /// <summary>Asks the pause check now and then while the agent works; a reason stops the agent, and the reason is returned.</summary>
    private async Task<string?> WatchForPauseAsync(Func<CancellationToken, Task<string?>>? check, CancellationTokenSource pause, CancellationToken done)
    {
        if (check is null)
        {
            return null;
        }

        while (!done.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_stopPollInterval * 5, done);
                if (await check(done) is { } reason)
                {
                    await pause.CancelAsync();
                    return reason;
                }
            }
            catch (OperationCanceledException)
            {
                return null; // the run ended
            }
            catch (Exception)
            {
                // The settings or the log could not be read just now: the next poll asks again, so a limit the
                // owner lowers meanwhile still pauses this run.
            }
        }

        return null;
    }

    private async Task<(RunWorkspace? Workspace, string? Error)> TryCreateWorkspaceAsync(string runId, RunSettings settings, Ticket ticket)
    {
        try
        {
            // A ticket's branch says what it is; an evaluation run is a throwaway repeat and keeps a name of its own.
            var branch = settings.EvaluationId is not null ? null
                : BranchNames.Clean(settings.Branch) is { Length: > 0 } chosen ? new BranchChoice(chosen, Exact: true)
                : new BranchChoice(BranchNames.FromPattern(settings.BranchPattern, ticket.Id, ticket.Title), Exact: false);
            return (await workspaces.CreateAsync(runId, settings.WorkingDirectory, settings.BaseRef, branch, CancellationToken.None), null);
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
