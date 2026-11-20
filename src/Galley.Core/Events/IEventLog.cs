namespace Galley.Core.Events;

/// <summary>An event together with its position in the log.</summary>
public sealed record StoredEvent(long Sequence, RunEvent Event);

/// <summary>
/// Append-only log of run events: the source of truth about runs.
/// </summary>
public interface IEventLog
{
    /// <summary>Appends an event and returns its sequence number.</summary>
    Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default);

    /// <summary>Reads events of one run in order, optionally only those after a given sequence.</summary>
    IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default);

    /// <summary>Reads events of all runs in order, after a given sequence (0 = from the beginning).</summary>
    IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default);
}
