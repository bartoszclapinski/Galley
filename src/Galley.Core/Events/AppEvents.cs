namespace Galley.Core.Events;

/// <summary>
/// Something the owner clicked in the app did not work (a merge GitHub refused, a push that failed…). The app
/// shows him the message; it is recorded so the Assistant can see it too when he asks what went wrong.
/// The RunId is an id of its own ("action-20261124-190231-ab12"): it is not a run.
/// </summary>
public sealed record ActionFailed : RunEvent
{
    public string? ProjectPath { get; init; }

    public string? TicketId { get; init; }

    /// <summary>The message as the owner saw it.</summary>
    public required string Error { get; init; }
}
