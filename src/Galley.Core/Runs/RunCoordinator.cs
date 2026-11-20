using System.Runtime.CompilerServices;
using System.Text;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Tickets;

namespace Galley.Core.Runs;

/// <summary>Settings of one run that do not come from the ticket.</summary>
public sealed record RunSettings
{
    public required string WorkingDirectory { get; init; }
    public string? Model { get; init; }

    /// <summary>Every run has a budget: exceeding it is never delegated to the agent.</summary>
    public required decimal MaxBudgetUsd { get; init; }
}

/// <summary>
/// Runs an agent on a ticket: records every event in the log first, then hands it on
/// (e.g. to the terminal), so whatever is shown is exactly what is stored.
/// </summary>
public sealed class RunCoordinator(IEventLog eventLog, IAgentAdapter adapter, string galleyHome)
{
    public async IAsyncEnumerable<StoredEvent> RunAsync(
        Ticket ticket,
        RunSettings settings,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var runId = NewRunId(ticket.Id);

        yield return await RecordAsync(new RunStarted
        {
            RunId = runId,
            TicketId = ticket.Id,
            TicketTitle = ticket.Title,
            Agent = adapter.Name,
            Model = settings.Model,
            WorkingDirectory = settings.WorkingDirectory,
        });

        var request = new AgentRunRequest
        {
            RunId = runId,
            Prompt = BuildPrompt(ticket),
            WorkingDirectory = settings.WorkingDirectory,
            Model = settings.Model,
            MaxBudgetUsd = settings.MaxBudgetUsd,
            NativeLogPath = Path.Combine(galleyHome, "runs", runId, "native.ndjson"),
        };

        await foreach (var @event in adapter.RunAsync(request, cancellationToken).WithCancellation(CancellationToken.None))
        {
            // Recording is not cancellable: once the agent produced an event, it belongs in the log.
            yield return await RecordAsync(@event);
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

        return prompt.ToString().TrimEnd();
    }

    private static string NewRunId(string ticketId) =>
        $"{ticketId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    private async Task<StoredEvent> RecordAsync(RunEvent @event) =>
        new(await eventLog.AppendAsync(@event, CancellationToken.None), @event);
}
