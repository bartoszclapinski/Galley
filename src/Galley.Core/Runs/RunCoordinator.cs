using System.Runtime.CompilerServices;
using System.Text;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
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
}

/// <summary>
/// Runs an agent on a ticket in its own worktree: records every event in the log first, then
/// hands it on (e.g. to the terminal), so whatever is shown is exactly what is stored.
/// When the agent stops, every change is committed on the run's branch, so nothing is lost.
/// </summary>
public sealed class RunCoordinator(
    IEventLog eventLog,
    IAgentAdapter adapter,
    IRunWorkspaces workspaces,
    string galleyHome,
    TimeSpan? stopPollInterval = null)
{
    private readonly TimeSpan _stopPollInterval = stopPollInterval ?? TimeSpan.FromSeconds(1);

    public async IAsyncEnumerable<StoredEvent> RunAsync(
        Ticket ticket,
        RunSettings settings,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var runId = NewRunId(ticket.Id);

        var started = await RecordAsync(new RunStarted
        {
            RunId = runId,
            TicketId = ticket.Id,
            TicketTitle = ticket.Title,
            Agent = adapter.Name,
            Model = settings.Model,
            WorkingDirectory = settings.WorkingDirectory,
            HostProcessId = Environment.ProcessId,
        });
        yield return started;

        var (workspace, workspaceError) = await TryCreateWorkspaceAsync(runId, settings);
        if (workspace is null)
        {
            yield return await RecordAsync(new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = workspaceError });
            yield break;
        }

        yield return await RecordAsync(new WorktreeCreated
        {
            RunId = runId,
            RepositoryRoot = workspace.RepositoryRoot,
            Path = workspace.Path,
            Branch = workspace.Branch,
            BaseRef = workspace.BaseRef,
            BaseCommit = workspace.BaseCommit,
        });

        // The run stops when the caller cancels or when a stop_requested event for it appears in the log.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var watcherDone = new CancellationTokenSource();
        var watcher = WatchForStopRequestAsync(runId, started.Sequence, stop, watcherDone.Token);
        try
        {
            var request = new AgentRunRequest
            {
                RunId = runId,
                Prompt = BuildPrompt(ticket),
                WorkingDirectory = workspace.Path,
                Model = settings.Model,
                MaxBudgetUsd = settings.MaxBudgetUsd,
                NativeLogPath = Path.Combine(galleyHome, "runs", runId, "native.ndjson"),
            };

            RunFinished? finished = null;
            await foreach (var @event in adapter.RunAsync(request, stop.Token).WithCancellation(CancellationToken.None))
            {
                if (@event is RunFinished f)
                {
                    finished = f; // held back: the run is finished only after its changes are committed
                    continue;
                }

                // Recording is not cancellable: once the agent produced an event, it belongs in the log.
                yield return await RecordAsync(@event);
            }

            await watcherDone.CancelAsync();
            await watcher;

            finished ??= new RunFinished { RunId = runId, Outcome = RunOutcome.Failed, Error = "The agent ended without reporting a result." };

            CommitInfo? commit = null;
            string? commitError = null;
            try
            {
                commit = await workspaces.CommitAllAsync(workspace, CommitMessage(ticket, runId, finished.Outcome), CancellationToken.None);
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
                    Error = $"{(finished.Error is null ? "" : finished.Error + "; ")}could not commit the changes: {commitError}",
                };
            }

            yield return await RecordAsync(finished with { OccurredAt = DateTimeOffset.UtcNow });
        }
        finally
        {
            // Also covers a consumer that stops iterating early: the watcher must not outlive the run.
            await watcherDone.CancelAsync();
        }
    }

    public static string BuildPrompt(Ticket ticket)
    {
        var prompt = new StringBuilder()
            .AppendLine($"You are working on ticket {ticket.Id}: {ticket.Title}")
            .AppendLine()
            .AppendLine(ticket.Body);

        if (ticket.Intent.Count > 0)
        {
            prompt.AppendLine()
                .AppendLine("The work is done only when every Intent line above is met.")
                .AppendLine("When you finish, list each Intent line and say whether it is met, partly met or missed, and how you checked it.");
        }

        prompt.AppendLine()
            .AppendLine("Do not commit: Galley commits your changes on this run's branch when you finish.");

        return prompt.ToString().TrimEnd();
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

    private static string CommitMessage(Ticket ticket, string runId, RunOutcome outcome) =>
        $"{ticket.Id}: {ticket.Title}\n\nGalley-Run: {runId}\nGalley-Outcome: {outcome.ToString().ToLowerInvariant()}";

    private static string NewRunId(string ticketId) =>
        $"{ticketId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    private async Task<StoredEvent> RecordAsync(RunEvent @event) =>
        new(await eventLog.AppendAsync(@event, CancellationToken.None), @event);
}
