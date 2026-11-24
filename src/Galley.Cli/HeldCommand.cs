using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Runs;

namespace Galley.Cli;

/// <summary>
/// What the command line does with work that today's budget does not cover: in a project registered in Galley
/// it is put in the queue the app shows (the owner's "Resume paused" starts it); anywhere else nobody would see
/// the queue, so it is refused. Either way nothing starts, and the exit code is 3.
/// </summary>
internal static class HeldCommand
{
    public const int NotStarted = 3;

    public sealed record Work(string Kind, string? TicketId, string Summary, IReadOnlyList<string> Arguments, decimal PlannedUsd, bool OpenBudget);

    public static async Task<int> HoldOrRefuseAsync(IEventLog eventLog, GalleyConfig config, string projectPath, string reason, IReadOnlyList<Work> work)
    {
        if (work.Count == 0 || config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, projectPath)) is not { } project)
        {
            Console.Error.WriteLine($"error: {reason}");
            return NotStarted;
        }

        Console.Error.WriteLine($"not started: {reason}");
        foreach (var item in work)
        {
            var added = await HeldWorkProjection.HoldAsync(eventLog, new WorkHeld
            {
                RunId = HeldWorkProjection.NewId(), ProjectPath = project.Path, Kind = item.Kind, TicketId = item.TicketId, Summary = item.Summary,
                Arguments = item.Arguments, PlannedUsd = item.PlannedUsd, OpenBudget = item.OpenBudget, Reason = reason, HeldBy = "cli",
            });
            Console.Error.WriteLine(added
                ? $"waiting: {item.Summary}; \"Resume paused\" in the Galley app starts it."
                : $"waiting: {item.Summary} was in the queue already.");
        }

        return NotStarted;
    }
}
