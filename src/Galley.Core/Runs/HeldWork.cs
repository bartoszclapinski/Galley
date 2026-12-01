using Galley.Core.Events;
using Galley.Core.Projects;

namespace Galley.Core.Runs;

/// <summary>Work that waits for the owner to resume it, as derived from the event log.</summary>
public sealed class HeldWorkProjection
{
    /// <summary>
    /// Why held work can no longer be started as it was asked for, or null when it still can. Held work is a
    /// command line recorded earlier; the ticket it is about may have moved on since (merged, dropped, started
    /// another way, another round). Starting it then would carry out a decision made about a different state.
    /// </summary>
    /// <param name="item">The ticket as it is now; null when it is not in the project any more.</param>
    public static string? Overtaken(WorkHeld held, PlanItem? item)
    {
        if (held.TicketId is null || held.Kind is not ("run" or "round" or "review"))
        {
            return null; // a retro or an evaluation is about the project, not about one ticket's state
        }

        if (item is not { SourcePath: not null })
        {
            return "the ticket is gone";
        }

        switch (item.State)
        {
            case TicketState.Running: return "the ticket is running";
            case TicketState.Done: return "the ticket was merged meanwhile";
            case TicketState.Dropped: return "the ticket was dropped meanwhile";
        }

        // A round or a review names the run it continues or judges: it must still be the ticket's latest.
        var about = held.Kind switch
        {
            "round" => ArgumentAfter(held.Arguments, "--continue"),
            "review" => held.Arguments.Count > 1 ? held.Arguments[1] : null,
            _ => null,
        };
        if (about is not null && item.LatestRun?.RunId != about)
        {
            return "the ticket has had another run meanwhile";
        }

        // A first run that was held, and the ticket was started another way since.
        return held.Kind == "run" && item.LatestRun is { } latest && latest.StartedAt > held.OccurredAt
            ? "the ticket was started another way meanwhile"
            : null;
    }

    private static string? ArgumentAfter(IReadOnlyList<string> arguments, string option)
    {
        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (arguments[i] == option)
            {
                return arguments[i + 1];
            }
        }

        return null;
    }

    private readonly Dictionary<string, WorkHeld> _waiting = [];

    public void Apply(StoredEvent stored)
    {
        switch (stored.Event)
        {
            case WorkHeld held:
                _waiting[held.RunId] = held;
                break;
            case WorkReleased released:
                _waiting.Remove(released.RunId);
                break;
        }
    }

    /// <summary>What waits in a project, oldest first: it is started in the order it was asked for.</summary>
    public IReadOnlyList<WorkHeld> Waiting(string projectPath) =>
        _waiting.Values.Where(h => ProjectPaths.Same(h.ProjectPath, projectPath)).OrderBy(h => h.OccurredAt).ThenBy(h => h.RunId, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Records work as waiting, unless the same kind of work for the same ticket waits in the project already
    /// (asking twice does not queue it twice). Returns whether it was added.
    /// </summary>
    public static async Task<bool> HoldAsync(IEventLog log, WorkHeld work, CancellationToken cancellationToken = default)
    {
        var waiting = new HeldWorkProjection();
        await foreach (var stored in log.ReadAfterAsync(0, cancellationToken))
        {
            waiting.Apply(stored);
        }

        if (waiting.Waiting(work.ProjectPath).Any(h => h.Kind == work.Kind && h.TicketId == work.TicketId))
        {
            return false;
        }

        await log.AppendAsync(work, cancellationToken);
        return true;
    }

    public static string NewId() => $"hold-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
}
