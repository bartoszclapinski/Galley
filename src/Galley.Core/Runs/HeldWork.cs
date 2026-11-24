using Galley.Core.Events;
using Galley.Core.Projects;

namespace Galley.Core.Runs;

/// <summary>Work that waits for the owner to resume it, as derived from the event log.</summary>
public sealed class HeldWorkProjection
{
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
